import base64
import ctypes
import io
import json
import os
import re
import subprocess
import sys
import traceback
from ctypes import wintypes
from pathlib import Path

import requests
from PIL import ImageGrab
from PySide6.QtCore import QFile, QIODevice, QObject, QRect, QThread, QTimer, Qt, QUrl, Signal, Slot
from PySide6.QtGui import QAction, QColor, QCursor, QGuiApplication, QIcon, QPainter, QPixmap
from PySide6.QtWebChannel import QWebChannel
from PySide6.QtWebEngineCore import QWebEngineScript, QWebEngineSettings
from PySide6.QtWebEngineWidgets import QWebEngineView
from PySide6.QtWidgets import QApplication, QMainWindow, QMenu, QSystemTrayIcon

NIM_URL = "https://integrate.api.nvidia.com/v1/chat/completions"
DEFAULT_MODEL = "nvidia/nemotron-3.5-super-vl-120b-a12b"
if os.name == "nt":
    ECHO_DIR = Path(os.environ.get("LOCALAPPDATA") or (Path.home() / "AppData" / "Local")) / "Echo"
else:
    ECHO_DIR = Path(os.environ.get("XDG_STATE_HOME") or (Path.home() / ".local" / "state")) / "Echo"
LEGACY_ECHO_DIR = Path(r"C:\Echo")
LOG_FILE = ECHO_DIR / "log.txt"
CFG_FILE = ECHO_DIR / "config.json"
LEGACY_LOG_FILE = LEGACY_ECHO_DIR / "log.txt"
LEGACY_CFG_FILE = LEGACY_ECHO_DIR / "config.json"
CRASH_FILE = ECHO_DIR / "crash.log"

MAX_TOKENS = 4096
HTTP_TIMEOUT = 45
HIT_PADDING = 6
VALID_STATES = {
    "idle", "greeting", "curious", "thinking", "working",
    "alerting", "finished", "blocked", "drowsy",
}

SYSTEM_PROMPT = """Sen Echo'sun: Windows PC'ye USB ile takılan, GrokBot yüzlü, zeki ve samimi bir masaüstü yapay zeka asistanısın.
Sana kullanıcının mesajıyla birlikte masaüstünün anlık ekran görüntüsü de gelebilir.
Kurallar:
1. Kısa, doğal ve net Türkçe cevap ver (1-2 cümle).
2. Yanıtına uygun yüz durumunu ("state") seç: idle, greeting, curious, thinking, working, alerting, finished, blocked, drowsy.
3. Kullanıcı şeklini değiştirmeni isterse ("shape") seç: sphere, squircle, star, heart, cloud, hexagon (istemezse "").
4. Sadece sistemde PowerShell komutu çalıştırmak gerçekten gerekiyorsa "cmd" alanına tek satır komut yaz (yoksa ""). Riskli komutlarda state'i mutlaka "alerting" yap.
Sadece geçerli JSON döndür:
{"reply": "...", "state": "idle", "shape": "", "cmd": ""}"""


# ----------------------------------------------------------------- helpers
def resource_path(rel_path: str) -> str:
    base = getattr(sys, "_MEIPASS", os.path.dirname(os.path.abspath(__file__)))
    return os.path.join(base, rel_path)


def append_log(line: str):
    try:
        ECHO_DIR.mkdir(parents=True, exist_ok=True)
        with open(LOG_FILE, "a", encoding="utf-8") as f:
            f.write(line.strip() + "\n")
    except Exception:
        pass


def install_crash_logger():
    def hook(exc_type, exc, tb):
        try:
            ECHO_DIR.mkdir(parents=True, exist_ok=True)
            with open(CRASH_FILE, "a", encoding="utf-8") as f:
                f.write("".join(traceback.format_exception(exc_type, exc, tb)) + "\n")
        except Exception:
            pass
        sys.__excepthook__(exc_type, exc, tb)

    sys.excepthook = hook


def capture_screen_base64() -> str:
    img = ImageGrab.grab()
    img.thumbnail((1280, 720))
    buf = io.BytesIO()
    img.convert("RGB").save(buf, format="JPEG", quality=72)
    return base64.b64encode(buf.getvalue()).decode("ascii")


def packet(reply: str, state: str = "idle", shape: str = "", cmd: str = "") -> str:
    return json.dumps(
        {"reply": reply, "state": state, "shape": shape, "cmd": cmd},
        ensure_ascii=False,
    )


def _find_json_object(text: str):
    decoder = json.JSONDecoder()
    idx = text.find("{")
    while idx != -1:
        try:
            obj, _ = decoder.raw_decode(text, idx)
            if isinstance(obj, dict) and "reply" in obj:
                return obj
        except ValueError:
            pass
        idx = text.find("{", idx + 1)
    return None


def parse_model_output(raw) -> dict:
    """Model çıktısını (think etiketi, markdown, yarım JSON, düz metin) güvenle ayrıştırır."""
    if not raw or not str(raw).strip():
        return {"reply": "Model boş yanıt döndürdü.", "state": "blocked", "shape": "", "cmd": ""}

    text = re.sub(r"<think>.*?</think>", "", str(raw), flags=re.DOTALL | re.IGNORECASE)
    low = text.lower()
    if "</think>" in low:  # açılış etiketi olmadan kapanış gelirse
        text = text[low.rindex("</think>") + len("</think>"):]
    elif "<think>" in low:  # token sınırında yarım kalmış düşünme bloğu
        text = text[:low.index("<think>")]
    text = text.strip()

    obj = _find_json_object(text)
    if obj is None:
        # Yarım kalmış JSON'dan en azından "reply" alanını kurtar
        m = re.search(r'"reply"\s*:\s*"((?:[^"\\]|\\.)*)', text, flags=re.DOTALL)
        if m:
            try:
                salvaged = json.loads('"' + m.group(1) + '"')
            except ValueError:
                salvaged = m.group(1)
            obj = {"reply": salvaged}
    if obj is None:
        plain = re.sub(r"```(?:json)?", "", text).strip("` \n")
        if not plain:
            return {"reply": "Model yanıtı üretemeden token sınırına ulaştı.", "state": "blocked", "shape": "", "cmd": ""}
        return {"reply": plain[:600], "state": "idle", "shape": "", "cmd": ""}

    state = str(obj.get("state") or "idle").lower()
    return {
        "reply": str(obj.get("reply") or "").strip(),
        "state": state if state in VALID_STATES else "idle",
        "shape": str(obj.get("shape") or "").strip().lower(),
        "cmd": str(obj.get("cmd") or "").strip(),
    }


# ----------------------------------------------------------------- workers
class NimWorker(QThread):
    finished_reply = Signal(str)

    def __init__(self, api_key: str, model: str, history: list, include_screen: bool):
        super().__init__()
        self.api_key = api_key
        self.model = model or DEFAULT_MODEL
        self.history = history
        self.include_screen = include_screen

    def run(self):
        try:
            self.finished_reply.emit(self._ask())
        except requests.Timeout:
            append_log("NIM zaman aşımı.")
            self.finished_reply.emit(packet("NIM yanıtı zaman aşımına uğradı (45 sn). Ekran görüntüsünü kapatıp tekrar dene.", "blocked"))
        except Exception as exc:
            append_log(f"NIM hata: {exc}")
            self.finished_reply.emit(packet(f"NIM bağlantısında hata oluştu: {str(exc)[:110]}", "blocked"))

    def _ask(self) -> str:
        if not self.api_key:
            return packet("NVIDIA NIM API anahtarı girilmemiş. Ayar simgesinden nvapi-... anahtarını kaydet.", "alerting")

        messages = [{"role": "system", "content": SYSTEM_PROMPT}]
        for idx, item in enumerate(self.history):
            is_last_user = idx == len(self.history) - 1 and item["role"] == "user"
            if is_last_user and self.include_screen:
                try:
                    b64 = capture_screen_base64()
                    messages.append({
                        "role": "user",
                        "content": [
                            {"type": "text", "text": item["text"]},
                            {"type": "image_url", "image_url": {"url": f"data:image/jpeg;base64,{b64}"}},
                        ],
                    })
                    continue
                except Exception:
                    pass
            messages.append({"role": item["role"], "content": item["text"]})

        payload = {
            "model": self.model,
            "messages": messages,
            "temperature": 0.4,
            "max_tokens": MAX_TOKENS,
        }
        headers = {
            "Authorization": f"Bearer {self.api_key}",
            "Content-Type": "application/json",
            "Accept": "application/json",
        }

        resp = requests.post(NIM_URL, headers=headers, json=payload, timeout=HTTP_TIMEOUT)
        if resp.status_code in (401, 403):
            return packet("NIM API anahtarı geçersiz ya da yetkisiz. Ayar'dan anahtarı kontrol et.", "alerting")
        if resp.status_code == 404:
            return packet("Model bulunamadı. Ayar'daki model adını kontrol et.", "blocked")
        if resp.status_code == 429:
            return packet("NIM istek limiti doldu, biraz sonra tekrar dene.", "blocked")
        resp.raise_for_status()

        choices = resp.json().get("choices") or []
        message = (choices[0].get("message") or {}) if choices else {}
        content = message.get("content") or message.get("reasoning_content")
        return json.dumps(parse_model_output(content), ensure_ascii=False)


class CmdWorker(QThread):
    finished_result = Signal(str)

    def __init__(self, cmd: str):
        super().__init__()
        self.cmd = cmd

    def run(self):
        try:
            script = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; " + self.cmd
            proc = subprocess.run(
                ["powershell", "-NoProfile", "-NonInteractive", "-Command", script],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=25,
                stdin=subprocess.DEVNULL,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
            out = (proc.stdout or proc.stderr or "Komut tamamlandı.").strip()
            append_log(f"CMD [{self.cmd}]: {out[:200]}")
            self.finished_result.emit(json.dumps({"ok": proc.returncode == 0, "output": out[:400]}, ensure_ascii=False))
        except subprocess.TimeoutExpired:
            self.finished_result.emit(json.dumps({"ok": False, "output": "Komut 25 saniyede bitmedi, durduruldu."}, ensure_ascii=False))
        except Exception as exc:
            self.finished_result.emit(json.dumps({"ok": False, "output": str(exc)}, ensure_ascii=False))


# ----------------------------------------------------------------- bridge
class EchoBridge(QObject):
    aiResponse = Signal(str)
    cmdResult = Signal(str)
    configResult = Signal(str)
    cursorMoved = Signal(int, int)

    def __init__(self, window: "EchoOverlayWindow"):
        super().__init__()
        self.window = window
        self.history = []
        self._workers = set()  # çalışan thread'lere referans tut (GC ile yok olmasın)
        self._nim_busy = False
        self._cmd_busy = False

    def _track(self, worker: QThread):
        self._workers.add(worker)
        worker.finished.connect(lambda w=worker: self._workers.discard(w))

    def _load_saved_config(self) -> dict:
        env_api_key = os.environ.get("NVIDIA_API_KEY", "").strip()
        cfg = {"apiKey": "", "model": DEFAULT_MODEL}
        config_path = CFG_FILE if CFG_FILE.exists() else LEGACY_CFG_FILE
        if config_path.exists():
            try:
                saved = json.loads(config_path.read_text(encoding="utf-8"))
                cfg.update({k: v for k, v in saved.items() if v})
            except Exception:
                pass
        if env_api_key:
            cfg["apiKey"] = env_api_key
        return cfg

    @Slot(result=str)
    def getInitInfo(self) -> str:
        self.window.mark_bridge_ready()
        is_new_pc = not LOG_FILE.exists() and not LEGACY_LOG_FILE.exists()
        if is_new_pc:
            append_log("Echo ilk kurulum: Yeni PC algılandı.")
        cfg = self._load_saved_config()
        return json.dumps({
            "isNewPc": is_new_pc,
            "apiKey": cfg["apiKey"],
            "model": cfg["model"],
        }, ensure_ascii=False)

    @Slot(str, str)
    def saveConfig(self, api_key: str, model: str):
        try:
            ECHO_DIR.mkdir(parents=True, exist_ok=True)
            CFG_FILE.write_text(json.dumps({
                "apiKey": api_key.strip(),
                "model": (model.strip() or DEFAULT_MODEL),
            }, indent=2), encoding="utf-8")
        except Exception as exc:
            self.configResult.emit(f"Ayarlar kaydedilemedi: {exc}")
            return
        self.configResult.emit("NIM ayarları kaydedildi.")

    @Slot(str)
    def setHitRects(self, rects_json: str):
        self.window.set_hit_rects(rects_json)

    @Slot(bool)
    def setClickThrough(self, transparent: bool):
        self.window.set_click_through(transparent)

    @Slot()
    def focusWindow(self):
        self.window.activateWindow()
        self.window.raise_()

    @Slot()
    def quitApp(self):
        self.window.quit_app()

    @Slot(str, str, str, bool)
    def askNim(self, text: str, api_key: str, model: str, include_screen: bool):
        if self._nim_busy:
            self.aiResponse.emit(packet("Önceki isteği hâlâ işliyorum, bitince tekrar yaz.", "thinking"))
            return
        self._nim_busy = True

        self.history.append({"role": "user", "text": text})
        self.history = self.history[-8:]
        append_log(f"Kullanıcı: {text}")

        saved_cfg = self._load_saved_config()
        resolved_key = api_key.strip() or saved_cfg["apiKey"]
        resolved_model = model.strip() or saved_cfg["model"]
        worker = NimWorker(resolved_key, resolved_model, list(self.history), include_screen)
        worker.finished_reply.connect(self._on_nim_done)
        self._track(worker)
        worker.start()

    @Slot(str)
    def _on_nim_done(self, payload_str: str):
        self._nim_busy = False
        try:
            data = json.loads(payload_str)
            reply = data.get("reply", "")
            if reply:
                self.history.append({"role": "assistant", "text": reply})
                append_log(f"Echo: {reply}")
        except Exception:
            pass
        self.aiResponse.emit(payload_str)

    @Slot(str)
    def runCommand(self, cmd: str):
        if not cmd.strip():
            return
        if self._cmd_busy:
            self.cmdResult.emit(json.dumps({"ok": False, "output": "Başka bir komut hâlâ çalışıyor."}, ensure_ascii=False))
            return
        self._cmd_busy = True
        worker = CmdWorker(cmd)
        worker.finished_result.connect(self._on_cmd_done)
        self._track(worker)
        worker.start()

    def _on_cmd_done(self, payload_str: str):
        self._cmd_busy = False
        self.cmdResult.emit(payload_str)


# ----------------------------------------------------------------- window
class EchoOverlayWindow(QMainWindow):
    def __init__(self):
        super().__init__()
        self.setWindowTitle("Echo")
        self.setWindowFlags(
            Qt.WindowType.FramelessWindowHint
            | Qt.WindowType.WindowStaysOnTopHint
            | Qt.WindowType.Tool
        )
        self.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground, True)
        self.setAttribute(Qt.WidgetAttribute.WA_ShowWithoutActivating, True)

        self.hit_rects = []
        self._hit_viewport = (0.0, 0.0)
        self._hit_rect_error = None
        self._click_through = None
        self._click_through_error = None
        self._last_cursor = None
        self._bridge_ready = False
        self._page_loaded = False
        self._page_load_tick = 0
        self._hit_query_pending = False
        self._hit_payload_received = False
        self._input_fail_safe = False
        self._input_failsafe_logged = False
        self._tick_count = 0

        self.setGeometry(QGuiApplication.primaryScreen().geometry())

        self.view = QWebEngineView(self)
        self.setCentralWidget(self.view)
        self.view.setMouseTracking(True)
        self.view.loadFinished.connect(self._on_page_loaded)
        self.view.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground, True)
        self.view.setContextMenuPolicy(Qt.ContextMenuPolicy.NoContextMenu)
        self.view.setStyleSheet("background: transparent;")
        self.view.page().setBackgroundColor(QColor(0, 0, 0, 0))
        self.view.page().windowCloseRequested.connect(self.quit_app)
        self.view.settings().setAttribute(QWebEngineSettings.WebAttribute.LocalContentCanAccessRemoteUrls, True)

        self.bridge = EchoBridge(self)
        self.channel = QWebChannel(self.view.page())
        self.channel.registerObject("echoBridge", self.bridge)
        self.view.page().setWebChannel(self.channel)
        channel_js = QFile(":/qtwebchannel/qwebchannel.js")
        if channel_js.open(QIODevice.OpenModeFlag.ReadOnly):
            channel_script = QWebEngineScript()
            channel_script.setName("Echo QWebChannel bootstrap")
            channel_script.setInjectionPoint(QWebEngineScript.InjectionPoint.DocumentCreation)
            channel_script.setWorldId(QWebEngineScript.ScriptWorldId.MainWorld)
            channel_script.setSourceCode(bytes(channel_js.readAll()).decode("utf-8"))
            self.view.page().scripts().insert(channel_script)
            channel_js.close()
            append_log("Qt WebChannel JS enjekte edildi.")
        else:
            append_log("Qt WebChannel JS resource okunamadı; yerel input fallback açık kalacak.")

        self.view.setUrl(QUrl.fromLocalFile(resource_path("ui.html")))
        self.show()

        # Güvenli varsayılan: arayüz rect'leri gelene kadar masaüstü tıklanabilir kalsın
        self.set_click_through(True)
        self.timer = QTimer(self)
        self.timer.setInterval(16)
        self.timer.timeout.connect(self._tick)
        self.timer.start()

    # -- click-through -------------------------------------------------------
    def set_hit_rects(self, rects_json: str) -> bool:
        try:
            payload = json.loads(rects_json)
            if isinstance(payload, dict):
                viewport_width = float(payload.get("width") or 0)
                viewport_height = float(payload.get("height") or 0)
                rect_data = payload.get("rects") or []
            else:  # Backward compatibility with an older UI payload.
                viewport_width = float(self.view.width())
                viewport_height = float(self.view.height())
                rect_data = payload
            if viewport_width <= 0 or viewport_height <= 0:
                self._hit_viewport = (0.0, 0.0)
                self.hit_rects = []
                return False

            rects = []
            for l, t, r, b in rect_data:
                l, t, r, b = map(float, (l, t, r, b))
                if r <= l or b <= t:
                    continue
                rects.append(QRect(
                    int(l) - HIT_PADDING,
                    int(t) - HIT_PADDING,
                    int(round(r - l)) + 2 * HIT_PADDING,
                    int(round(b - t)) + 2 * HIT_PADDING,
                ))
            self._hit_viewport = (viewport_width, viewport_height)
            self.hit_rects = rects
            self._hit_rect_error = None
            return True
        except Exception as exc:
            error = str(exc)
            if error != self._hit_rect_error:
                append_log(f"Tıklama alanları güncellenemedi: {error}")
                self._hit_rect_error = error
            return False

    def _on_page_loaded(self, ok: bool):
        self._page_loaded = bool(ok)
        self._page_load_tick = self._tick_count
        append_log(f"Arayüz sayfası yüklendi: {'evet' if ok else 'hayır'}")
        if not ok:
            self._input_fail_safe = True
            self.set_click_through(False)

    def mark_bridge_ready(self):
        if not self._bridge_ready:
            append_log("WebChannel bağlantısı kuruldu.")
        self._bridge_ready = True

    def _request_hit_rects(self):
        if not self._page_loaded or self._hit_query_pending:
            return
        self._hit_query_pending = True
        self.view.page().runJavaScript(
            "typeof window.echoGetHitRects === 'function' ? window.echoGetHitRects() : null",
            self._on_hit_rects,
        )

    def _on_hit_rects(self, payload):
        self._hit_query_pending = False
        if isinstance(payload, str) and payload:
            if self.set_hit_rects(payload):
                self._input_fail_safe = False
                if not self._hit_payload_received:
                    append_log("WebEngine hitbox sorgusu yanıt verdi.")
                    self._hit_payload_received = True
        elif not self._hit_payload_received:
            append_log("WebEngine hitbox sorgusu henüz yanıt vermedi.")

    def _tick(self):
        self._tick_count += 1
        if self._tick_count % 5 == 0:
            self._request_hit_rects()

        # Hit rectangles are CSS pixels; normalize Qt's widget-local cursor
        # coordinates to the exact viewport reported by the WebView. Windows
        # display scaling can make these dimensions differ.
        local = self.view.mapFromGlobal(QCursor.pos())
        viewport_width, viewport_height = self._hit_viewport
        widget_width = max(1, self.view.width())
        widget_height = max(1, self.view.height())
        css_x = round(local.x() * viewport_width / widget_width) if viewport_width else local.x()
        css_y = round(local.y() * viewport_height / widget_height) if viewport_height else local.y()
        key = (css_x, css_y)
        if key != self._last_cursor:
            self._last_cursor = key
            if self._bridge_ready:
                self.bridge.cursorMoved.emit(css_x, css_y)
            elif self._page_loaded:
                self.view.page().runJavaScript(
                    f"if (window.echoSetCursor) window.echoSetCursor({css_x}, {css_y});"
                )

        inside = any(rect.contains(css_x, css_y) for rect in self.hit_rects)
        # Etkileşim sırasında (ör. yazı seçerken) fare dışarı kayarsa pencere tıklanabilir kalsın
        if not inside and not self._click_through and QGuiApplication.mouseButtons() != Qt.MouseButton.NoButton:
            inside = True
        if (
            self._page_loaded
            and not self._hit_payload_received
            and self._tick_count - self._page_load_tick > 125
        ):
            self._input_fail_safe = True
            if not self._input_failsafe_logged:
                append_log("Hitbox verisi gelmedi; tıklama kilidini önlemek için pencere etkileşimli bırakıldı.")
                self._input_failsafe_logged = True
        self.set_click_through(not inside and not self._input_fail_safe)

    def set_click_through(self, enable: bool):
        if sys.platform != "win32" or enable == self._click_through:
            return
        try:
            hwnd = int(self.winId())
            GWL_EXSTYLE = -20
            WS_EX_LAYERED = 0x00080000
            WS_EX_TRANSPARENT = 0x00000020
            user32 = ctypes.WinDLL("user32", use_last_error=True)
            user32.GetWindowLongW.argtypes = [wintypes.HWND, ctypes.c_int]
            user32.GetWindowLongW.restype = ctypes.c_long
            user32.SetWindowLongW.argtypes = [wintypes.HWND, ctypes.c_int, ctypes.c_long]
            user32.SetWindowLongW.restype = ctypes.c_long
            user32.SetWindowPos.argtypes = [
                wintypes.HWND, wintypes.HWND,
                ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int,
                wintypes.UINT,
            ]
            user32.SetWindowPos.restype = wintypes.BOOL
            style = user32.GetWindowLongW(hwnd, GWL_EXSTYLE)
            if enable:
                new_style = style | WS_EX_LAYERED | WS_EX_TRANSPARENT
            else:
                new_style = (style | WS_EX_LAYERED) & ~WS_EX_TRANSPARENT
            ctypes.set_last_error(0)
            previous_style = user32.SetWindowLongW(hwnd, GWL_EXSTYLE, new_style)
            if previous_style == 0 and ctypes.get_last_error():
                raise ctypes.WinError(ctypes.get_last_error())
            # Windows caches some style changes until SetWindowPos refreshes the frame.
            refreshed = user32.SetWindowPos(
                hwnd, None, 0, 0, 0, 0,
                0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020,  # NOSIZE | NOMOVE | NOZORDER | NOACTIVATE | FRAMECHANGED
            )
            if not refreshed:
                raise ctypes.WinError(ctypes.get_last_error())
            actual_style = user32.GetWindowLongW(hwnd, GWL_EXSTYLE)
            if bool(actual_style & WS_EX_TRANSPARENT) != enable:
                raise RuntimeError("Windows did not apply the requested click-through style")
            self._click_through = enable
            self._click_through_error = None
            append_log(
                f"Click-through {'açık' if enable else 'kapalı'}; "
                f"hitbox sayısı={len(self.hit_rects)}"
            )
        except Exception as exc:
            # Leave the cached state unchanged so the next timer tick can retry.
            error = str(exc)
            if error != self._click_through_error:
                append_log(f"Click-through güncellenemedi: {error}")
                self._click_through_error = error

    # -- çıkış ---------------------------------------------------------------
    def quit_app(self):
        self.timer.stop()
        QApplication.quit()
        QTimer.singleShot(2000, lambda: os._exit(0))  # takılı thread varsa zorla kapat


# ----------------------------------------------------------------- tray
def make_tray_icon() -> QIcon:
    pix = QPixmap(64, 64)
    pix.fill(Qt.GlobalColor.transparent)
    painter = QPainter(pix)
    painter.setRenderHint(QPainter.RenderHint.Antialiasing, True)
    painter.setBrush(QColor(56, 189, 248))
    painter.setPen(Qt.PenStyle.NoPen)
    painter.drawEllipse(6, 6, 52, 52)
    painter.setBrush(QColor(255, 255, 255))
    painter.drawEllipse(20, 24, 8, 14)
    painter.drawEllipse(36, 24, 8, 14)
    painter.end()
    return QIcon(pix)


def setup_tray(app: QApplication, win: EchoOverlayWindow):
    if not QSystemTrayIcon.isSystemTrayAvailable():
        return None
    tray = QSystemTrayIcon(make_tray_icon(), app)
    tray.setToolTip("Echo")
    menu = QMenu()

    act_chat = QAction("Sohbeti aç", menu)
    act_chat.triggered.connect(lambda: win.view.page().runJavaScript(
        "document.getElementById('btnOpenChat').click();"))
    act_toggle = QAction("Echo'yu gizle / göster", menu)
    act_toggle.triggered.connect(lambda: win.setVisible(not win.isVisible()))
    act_quit = QAction("Çıkış", menu)
    act_quit.triggered.connect(win.quit_app)

    menu.addAction(act_chat)
    menu.addAction(act_toggle)
    menu.addSeparator()
    menu.addAction(act_quit)
    tray.setContextMenu(menu)
    tray.show()
    tray._menu = menu  # referansları canlı tut
    tray._actions = (act_chat, act_toggle, act_quit)
    return tray


def main():
    install_crash_logger()
    app = QApplication(sys.argv)
    app.setQuitOnLastWindowClosed(False)
    win = EchoOverlayWindow()
    tray = setup_tray(app, win)
    code = app.exec()
    if tray:
        tray.hide()
    os._exit(code)


if __name__ == "__main__":
    main()

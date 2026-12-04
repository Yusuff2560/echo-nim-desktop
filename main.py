import ctypes
import json
import os
import re
import subprocess
import sys
import time
import traceback
from ctypes import wintypes
from pathlib import Path

import requests
from PySide6.QtCore import QFile, QIODevice, QObject, QPoint, QRect, QThread, QTimer, Qt, QUrl, Signal, Slot
from PySide6.QtGui import QAction, QColor, QCursor, QGuiApplication, QIcon, QPainter, QPixmap
from PySide6.QtWebChannel import QWebChannel
from PySide6.QtWebEngineCore import QWebEngineScript, QWebEngineSettings
from PySide6.QtWebEngineWidgets import QWebEngineView
from PySide6.QtWidgets import QApplication, QMainWindow, QMenu, QSystemTrayIcon

import control
from skills import build_system_prompt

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
MAX_AGENT_STEPS = 6
HIT_PADDING = 6
VALID_STATES = {
    "idle", "greeting", "curious", "thinking", "working",
    "alerting", "finished", "blocked", "drowsy",
}

SYSTEM_PROMPT = build_system_prompt()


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


def packet(reply: str, state: str = "idle", shape: str = "", cmd: str = "", actions=None) -> str:
    return json.dumps(
        {
            "reply": reply,
            "state": state,
            "shape": shape,
            "cmd": cmd,
            "actions": actions or [],
            "continue": False,
        },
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
            return {
                "reply": "Model yanıtı üretemeden token sınırına ulaştı.",
                "state": "blocked",
                "shape": "",
                "cmd": "",
                "actions": [],
                "continue": False,
            }
        return {"reply": plain[:600], "state": "idle", "shape": "", "cmd": "", "actions": [], "continue": False}

    state = str(obj.get("state") or "idle").lower()
    raw_actions = obj.get("actions")
    actions = [a for a in raw_actions if isinstance(a, dict)] if isinstance(raw_actions, list) else []
    return {
        "reply": str(obj.get("reply") or "").strip(),
        "state": state if state in VALID_STATES else "idle",
        "shape": str(obj.get("shape") or "").strip().lower(),
        "cmd": str(obj.get("cmd") or "").strip(),
        "actions": actions,
        "continue": bool(obj.get("continue")),
    }


def _describe_action(act: dict) -> str:
    kind = str(act.get("type") or "").lower()
    if kind == "click":
        return f"Tıklanıyor ({act.get('x', 0)}, {act.get('y', 0)})"
    if kind == "move":
        return f"İmleç taşınıyor ({act.get('x', 0)}, {act.get('y', 0)})"
    if kind == "drag":
        return f"Sürükleniyor ({act.get('x1', 0)},{act.get('y1', 0)} → {act.get('x2', 0)},{act.get('y2', 0)})"
    if kind == "scroll":
        return "Sayfa kaydırılıyor"
    if kind == "type":
        preview = str(act.get("text") or "")[:24]
        return f"Yazılıyor: {preview}"
    if kind == "hotkey":
        return f"Kısayol: {act.get('keys', '')}"
    if kind == "open":
        return f"Açılıyor: {str(act.get('target') or '')[:32]}"
    if kind == "focus":
        return f"Odaklanılıyor: {str(act.get('title') or '')[:28]}"
    if kind == "wait":
        return "Bekleniyor..."
    return kind or "İşlem"


# ----------------------------------------------------------------- workers
class NimWorker(QThread):
    finished_reply = Signal(str)
    step_update = Signal(str)
    cursor_event = Signal(str)
    aura_event = Signal(bool, str)

    def __init__(
        self,
        api_key: str,
        model: str,
        history: list,
        include_screen: bool,
        echo_hwnd: int = 0,
        coord_mapper=None,
    ):
        super().__init__()
        self.api_key = api_key
        self.model = model or DEFAULT_MODEL
        self.history = history
        self.include_screen = include_screen
        self.echo_hwnd = int(echo_hwnd or 0)
        self.coord_mapper = coord_mapper
        self._last_shot = None
        self._aborted = False

    def abort(self):
        self._aborted = True

    def _emit_cursor(self, active: bool, sx: int = 0, sy: int = 0, click: bool = False, label: str = ""):
        if not active:
            self.cursor_event.emit(json.dumps({"active": False}))
            return
        if self.coord_mapper:
            cx, cy = self.coord_mapper(sx, sy)
        else:
            cx, cy = sx, sy
        self.cursor_event.emit(
            json.dumps({"active": True, "x": cx, "y": cy, "click": click, "label": label}, ensure_ascii=False)
        )

    def _map_point(self, x, y):
        if self._last_shot:
            return control.to_screen(x, y, self._last_shot)
        return int(round(float(x))), int(round(float(y)))

    def _run_actions(self, actions: list) -> list:
        results = []
        if any(str(a.get("type") or "").lower() in {"click", "type", "hotkey", "scroll", "drag"} for a in actions):
            if self.echo_hwnd:
                control.focus_previous_window(self.echo_hwnd)
                time.sleep(0.05)

        for act in actions:
            if self._aborted or control.escape_pressed():
                results.append("İptal edildi (ESC)")
                break
            kind = str(act.get("type") or "").strip().lower()
            desc = _describe_action(act)
            self.step_update.emit(desc)
            try:
                if kind == "open":
                    control.open_target(act.get("target", ""))
                    time.sleep(0.35)
                elif kind == "focus":
                    control.focus_window_by_title(act.get("title", ""), exclude_hwnd=self.echo_hwnd)
                    time.sleep(0.15)
                elif kind == "move":
                    sx, sy = self._map_point(act.get("x", 0), act.get("y", 0))
                    self._emit_cursor(True, sx, sy, click=False, label="")
                    control.move(sx, sy)
                elif kind == "click":
                    sx, sy = self._map_point(act.get("x", 0), act.get("y", 0))
                    btn = str(act.get("button") or "left").lower()
                    cnt = int(act.get("count") or 1)
                    self._emit_cursor(True, sx, sy, click=True, label="")
                    time.sleep(0.06)
                    control.click(sx, sy, button=btn, count=cnt)
                elif kind == "drag":
                    sx1, sy1 = self._map_point(act.get("x1", 0), act.get("y1", 0))
                    sx2, sy2 = self._map_point(act.get("x2", 0), act.get("y2", 0))
                    self._emit_cursor(True, sx1, sy1, click=True, label="")
                    control.drag(sx1, sy1, sx2, sy2)
                    self._emit_cursor(True, sx2, sy2, click=False, label="")
                elif kind == "scroll":
                    sx, sy = self._map_point(act.get("x", 600), act.get("y", 400))
                    self._emit_cursor(True, sx, sy, click=False, label="Kaydır")
                    control.scroll(sx, sy, float(act.get("amount") or 3))
                elif kind == "type":
                    control.type_text(str(act.get("text") or ""))
                elif kind == "hotkey":
                    control.hotkey(str(act.get("keys") or ""))
                elif kind == "wait":
                    ms = min(max(int(act.get("ms") or 300), 50), 4000)
                    time.sleep(ms / 1000.0)
                else:
                    results.append(f"Bilinmeyen eylem: {kind}")
                    continue
                results.append(f"OK: {desc}")
                time.sleep(0.04)
            except Exception as exc:
                results.append(f"HATA ({desc}): {exc}")
        return results

    def run(self):
        loop_notes = []
        last_reply = None
        try:
            for step in range(MAX_AGENT_STEPS):
                if self._aborted or control.escape_pressed():
                    last_reply = packet("İşlem durduruldu.", "idle")
                    break

                self.step_update.emit("Ekran analiz ediliyor..." if self.include_screen else "Düşünüyor...")
                raw_json = self._ask(extra_notes=loop_notes)
                parsed = json.loads(raw_json)
                actions = parsed.get("actions") or []
                if not actions:
                    last_reply = raw_json
                    break

                self.aura_event.emit(True, "control")
                results = self._run_actions(actions)
                append_log(f"Aksiyonlar (adım {step + 1}): {'; '.join(results)}")

                if self._aborted or control.escape_pressed():
                    last_reply = packet("Kontrol kullanıcı tarafından durduruldu.", "idle")
                    break

                if parsed.get("continue") and step < MAX_AGENT_STEPS - 1:
                    summary = "; ".join(results)
                    loop_notes.append(
                        f"Adım {step + 1} tamamlandı ({summary}). Güncel ekran görüntüsüne bakarak sıradaki adımı belirle veya bitir."
                    )
                    time.sleep(0.22)
                    continue

                if not parsed.get("reply"):
                    parsed["reply"] = "Tamamlandı."
                if parsed.get("state") == "idle":
                    parsed["state"] = "finished"
                last_reply = json.dumps(parsed, ensure_ascii=False)
                break

            if last_reply is None:
                last_reply = packet("Maksimum kontrol adımına ulaşıldı.", "finished")
            self.finished_reply.emit(last_reply)
        except requests.Timeout:
            append_log("NIM zaman aşımı.")
            self.finished_reply.emit(packet("NIM yanıtı zaman aşımına uğradı (45 sn). Ekran görüntüsünü kapatıp tekrar dene.", "blocked"))
        except Exception as exc:
            append_log(f"NIM hata: {exc}")
            self.finished_reply.emit(packet(f"NIM bağlantısında hata oluştu: {str(exc)[:110]}", "blocked"))
        finally:
            self._emit_cursor(False)
            self.aura_event.emit(False, "idle")

    def _build_screen_context(self, shot: dict) -> str:
        fg = control.foreground_title() or "(yok)"
        wins = [w["title"] for w in control.list_windows(exclude_hwnd=self.echo_hwnd, limit=10)]
        cx, cy = control.cursor_pos()
        return (
            f"[EKRAN BAĞLAMI]\n"
            f"Görüntü koordinat uzayı: {shot['img_w']}x{shot['img_h']} (ızgara adımı {control.GRID_STEP}px; "
            f"gerçek ekran {shot['screen_w']}x{shot['screen_h']})\n"
            f"Aktif pencere: {fg}\n"
            f"Açık pencereler: {', '.join(wins) if wins else '(yok)'}\n"
            f"Fiziksel imleç: ({cx}, {cy})"
        )

    def _ask(self, extra_notes=None) -> str:
        if not self.api_key:
            return packet("NVIDIA NIM API anahtarı girilmemiş. Ayar simgesinden nvapi-... anahtarını kaydet.", "alerting")

        self._last_shot = None
        messages = [{"role": "system", "content": SYSTEM_PROMPT}]
        for idx, item in enumerate(self.history):
            is_last_user = idx == len(self.history) - 1 and item["role"] == "user"
            if is_last_user and self.include_screen:
                try:
                    shot = control.capture_screen(max_width=1600, grid=True, quality=80)
                    self._last_shot = shot
                    ctx = self._build_screen_context(shot)
                    prompt_text = f"{item['text']}\n\n{ctx}"
                    if extra_notes:
                        prompt_text += "\n\n[YÜRÜTME GEÇMİŞİ]\n" + "\n".join(extra_notes)
                    messages.append({
                        "role": "user",
                        "content": [
                            {"type": "text", "text": prompt_text},
                            {"type": "image_url", "image_url": {"url": f"data:image/jpeg;base64,{shot['b64']}"}},
                        ],
                    })
                    continue
                except Exception:
                    pass
            content_txt = item["text"]
            if is_last_user and extra_notes:
                content_txt += "\n\n[YÜRÜTME GEÇMİŞİ]\n" + "\n".join(extra_notes)
            messages.append({"role": item["role"], "content": content_txt})

        payload = {
            "model": self.model,
            "messages": messages,
            "temperature": 0.3,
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
    agentStep = Signal(str)
    aiCursor = Signal(str)
    agentAura = Signal(bool, str)
    cmdResult = Signal(str)
    configResult = Signal(str)
    cursorMoved = Signal(int, int)

    def __init__(self, window: "EchoOverlayWindow"):
        super().__init__()
        self.window = window
        self.history = []
        self._workers = set()  # çalışan thread'lere referans tut (GC ile yok olmasın)
        self._active_nim = None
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
        hwnd = int(self.window.winId()) if hasattr(self.window, "winId") else 0
        mapper = getattr(self.window, "physical_to_css", None)
        worker = NimWorker(
            resolved_key,
            resolved_model,
            list(self.history),
            include_screen,
            echo_hwnd=hwnd,
            coord_mapper=mapper,
        )
        self._active_nim = worker
        worker.finished_reply.connect(self._on_nim_done)
        worker.step_update.connect(self.agentStep.emit)
        worker.cursor_event.connect(self.aiCursor.emit)
        worker.aura_event.connect(self.agentAura.emit)
        self._track(worker)
        worker.start()

    @Slot()
    def abortAgent(self):
        if self._active_nim is not None:
            self._active_nim.abort()

    @Slot(str)
    def _on_nim_done(self, payload_str: str):
        self._nim_busy = False
        self._active_nim = None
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

    @Slot(str)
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
        self._coord_cache = (0, 0, 1, 1, 0.0, 0.0, 1.0)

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
        if sys.platform == "win32" and not os.environ.get("ECHO_NO_CAPTURE_AFFINITY"):
            control.exclude_from_capture(int(self.winId()))

        # Güvenli varsayılan: arayüz rect'leri gelene kadar masaüstü tıklanabilir kalsın
        self.set_click_through(True)
        self.timer = QTimer(self)
        self.timer.setInterval(16)
        self.timer.timeout.connect(self._tick)
        self.timer.start()

    def physical_to_css(self, sx: int, sy: int):
        ox, oy, widget_width, widget_height, viewport_width, viewport_height, dpr = self._coord_cache
        lx = (sx / dpr) - ox
        ly = (sy / dpr) - oy
        css_x = round(lx * viewport_width / widget_width) if viewport_width else round(lx)
        css_y = round(ly * viewport_height / widget_height) if viewport_height else round(ly)
        return css_x, css_y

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
        origin = self.view.mapToGlobal(QPoint(0, 0))
        viewport_width, viewport_height = self._hit_viewport
        widget_width = max(1, self.view.width())
        widget_height = max(1, self.view.height())
        dpr = max(1.0, float(self.devicePixelRatioF()))
        self._coord_cache = (
            origin.x(), origin.y(), widget_width, widget_height,
            viewport_width, viewport_height, dpr,
        )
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

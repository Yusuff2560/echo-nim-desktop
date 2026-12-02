import base64
import ctypes
import io
import json
import os
import subprocess
import sys
from pathlib import Path

import requests
from PIL import ImageGrab
from PySide6.QtCore import QObject, QThread, Qt, QUrl, Signal, Slot
from PySide6.QtGui import QColor
from PySide6.QtWebChannel import QWebChannel
from PySide6.QtWebEngineCore import QWebEngineSettings
from PySide6.QtWebEngineWidgets import QWebEngineView
from PySide6.QtWidgets import QApplication, QMainWindow

NIM_URL = "https://integrate.api.nvidia.com/v1/chat/completions"
DEFAULT_MODEL = "nvidia/nemotron-3.5-super-vl-120b-a12b"
ECHO_DIR = Path(r"C:\Echo")
LOG_FILE = ECHO_DIR / "log.txt"
CFG_FILE = ECHO_DIR / "config.json"

SYSTEM_PROMPT = """Sen Echo'sun: Windows PC'ye USB ile takılan, GrokBot yüzlü, zeki ve samimi bir masaüstü yapay zeka asistanısın.
Sana kullanıcının mesajıyla birlikte masaüstünün anlık ekran görüntüsü de gelebilir.
Kurallar:
1. Kısa, doğal ve net Türkçe cevap ver (1-2 cümle).
2. Yanıtına uygun yüz durumunu ("state") seç: idle, greeting, curious, thinking, working, alerting, finished, blocked, drowsy.
3. Kullanıcı şeklini değiştirmeni isterse ("shape") seç: sphere, squircle, star, heart, cloud, hexagon (istemezse "").
4. Sadece sistemde PowerShell komutu çalıştırmak gerçekten gerekiyorsa "cmd" alanına tek satır komut yaz (yoksa ""). Riskli komutlarda state'i mutlaka "alerting" yap.
Sadece geçerli JSON döndür:
{"reply": "...", "state": "idle", "shape": "", "cmd": ""}"""


def resource_path(rel_path: str) -> str:
    base = getattr(sys, "_MEIPASS", os.path.dirname(os.path.abspath(__file__)))
    return os.path.join(base, rel_path)


def capture_screen_base64() -> str:
    img = ImageGrab.grab()
    img.thumbnail((1280, 720))
    buf = io.BytesIO()
    img.save(buf, format="JPEG", quality=72)
    return base64.b64encode(buf.getvalue()).decode("ascii")


def append_log(line: str):
    ECHO_DIR.mkdir(parents=True, exist_ok=True)
    with open(LOG_FILE, "a", encoding="utf-8") as f:
        f.write(line.strip() + "\n")


class NimWorker(QThread):
    finished_reply = Signal(str)

    def __init__(self, api_key: str, model: str, history: list, include_screen: bool):
        super().__init__()
        self.api_key = api_key
        self.model = model or DEFAULT_MODEL
        self.history = history
        self.include_screen = include_screen

    def run(self):
        if not self.api_key:
            self.finished_reply.emit(json.dumps({
                "reply": "NVIDIA NIM API anahtarı girilmemiş. Ayar simgesinden nvapi-... anahtarını kaydet.",
                "state": "alerting",
                "shape": "",
                "cmd": ""
            }, ensure_ascii=False))
            return

        messages = [{"role": "system", "content": SYSTEM_PROMPT}]
        for idx, item in enumerate(self.history):
            is_last_user = (idx == len(self.history) - 1 and item["role"] == "user")
            if is_last_user and self.include_screen:
                try:
                    b64 = capture_screen_base64()
                    messages.append({
                        "role": "user",
                        "content": [
                            {"type": "text", "text": item["text"]},
                            {"type": "image_url", "image_url": {"url": f"data:image/jpeg;base64,{b64}"}}
                        ]
                    })
                except Exception:
                    messages.append({"role": "user", "content": item["text"]})
            else:
                messages.append({"role": item["role"], "content": item["text"]})

        payload = {
            "model": self.model,
            "messages": messages,
            "temperature": 0.4,
            "max_tokens": 512
        }
        headers = {
            "Authorization": f"Bearer {self.api_key}",
            "Content-Type": "application/json",
            "Accept": "application/json"
        }

        try:
            resp = requests.post(NIM_URL, headers=headers, json=payload, timeout=45)
            resp.raise_for_status()
            raw = resp.json()["choices"][0]["message"]["content"].strip()
            if raw.startswith("```"):
                raw = raw.strip("`")
                if raw.startswith("json"):
                    raw = raw[4:].strip()
            parsed = json.loads(raw)
            self.finished_reply.emit(json.dumps(parsed, ensure_ascii=False))
        except Exception as exc:
            self.finished_reply.emit(json.dumps({
                "reply": f"NIM bağlantısında hata oluştu: {str(exc)[:110]}",
                "state": "blocked",
                "shape": "",
                "cmd": ""
            }, ensure_ascii=False))


class EchoBridge(QObject):
    aiResponse = Signal(str)
    cmdResult = Signal(str)

    def __init__(self, window: "EchoOverlayWindow"):
        super().__init__()
        self.window = window
        self.history = []
        self.worker = None

    @Slot(result=str)
    def getInitInfo(self) -> str:
        is_new_pc = not LOG_FILE.exists()
        if is_new_pc:
            append_log("Echo ilk kurulum: Yeni PC algılandı.")
        cfg = {"apiKey": os.environ.get("NVIDIA_API_KEY", ""), "model": DEFAULT_MODEL}
        if CFG_FILE.exists():
            try:
                saved = json.loads(CFG_FILE.read_text(encoding="utf-8"))
                cfg.update({k: v for k, v in saved.items() if v})
            except Exception:
                pass
        return json.dumps({
            "isNewPc": is_new_pc,
            "apiKey": cfg["apiKey"],
            "model": cfg["model"]
        }, ensure_ascii=False)

    @Slot(str, str)
    def saveConfig(self, api_key: str, model: str):
        ECHO_DIR.mkdir(parents=True, exist_ok=True)
        CFG_FILE.write_text(json.dumps({
            "apiKey": api_key.strip(),
            "model": (model.strip() or DEFAULT_MODEL)
        }, indent=2), encoding="utf-8")

    @Slot(bool)
    def setClickThrough(self, transparent: bool):
        self.window.set_click_through(transparent)

    @Slot(str, str, str, bool)
    def askNim(self, text: str, api_key: str, model: str, include_screen: bool):
        self.history.append({"role": "user", "text": text})
        if len(self.history) > 8:
            self.history = self.history[-8:]
        append_log(f"Kullanıcı: {text}")

        self.worker = NimWorker(api_key.strip(), model.strip(), list(self.history), include_screen)
        self.worker.finished_reply.connect(self._on_nim_done)
        self.worker.start()

    def _on_nim_done(self, payload_str: str):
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
        try:
            proc = subprocess.run(
                ["powershell", "-NoProfile", "-Command", cmd],
                capture_output=True, text=True, timeout=25
            )
            out = (proc.stdout or proc.stderr or "Komut tamamlandı.").strip()
            append_log(f"CMD [{cmd}]: {out[:200]}")
            self.cmdResult.emit(json.dumps({"ok": proc.returncode == 0, "output": out[:400]}, ensure_ascii=False))
        except Exception as exc:
            self.cmdResult.emit(json.dumps({"ok": False, "output": str(exc)}, ensure_ascii=False))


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

        screen = QGuiApplication.primaryScreen().geometry()
        self.setGeometry(screen)

        self.view = QWebEngineView(self)
        self.view.setGeometry(0, 0, screen.width(), screen.height())
        self.view.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground, True)
        self.view.page().setBackgroundColor(QColor(0, 0, 0, 0))
        self.view.settings().setAttribute(QWebEngineSettings.WebAttribute.LocalContentCanAccessRemoteUrls, True)

        self.bridge = EchoBridge(self)
        self.channel = QWebChannel(self.view.page())
        self.channel.registerObject("echoBridge", self.bridge)
        self.view.page().setWebChannel(self.channel)

        self.view.setUrl(QUrl.fromLocalFile(resource_path("ui.html")))
        self.show()

    def set_click_through(self, enable: bool):
        if sys.platform != "win32":
            return
        try:
            hwnd = int(self.winId())
            GWL_EXSTYLE = -20
            WS_EX_LAYERED = 0x00080000
            WS_EX_TRANSPARENT = 0x00000020
            user32 = ctypes.windll.user32
            style = user32.GetWindowLongW(hwnd, GWL_EXSTYLE)
            if enable:
                user32.SetWindowLongW(hwnd, GWL_EXSTYLE, style | WS_EX_LAYERED | WS_EX_TRANSPARENT)
            else:
                user32.SetWindowLongW(hwnd, GWL_EXSTYLE, (style | WS_EX_LAYERED) & ~WS_EX_TRANSPARENT)
        except Exception:
            pass


def main():
    app = QApplication(sys.argv)
    win = EchoOverlayWindow()
    sys.exit(app.exec())


if __name__ == "__main__":
    main()

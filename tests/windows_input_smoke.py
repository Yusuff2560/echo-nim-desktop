"""End-to-end Windows smoke test for Echo's overlay input path.

Runs the actual Qt WebEngine page in a visible top-level window, moves the OS
cursor with SetCursorPos, clicks UI controls with SendInput, and checks page
state through runJavaScript. This is intentionally Windows-only.
"""

import ctypes
import json
import sys
import time
from ctypes import wintypes
from pathlib import Path

if sys.platform != "win32":
    raise SystemExit("windows_input_smoke.py must run on Windows")

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from PySide6.QtCore import QPoint, QTimer  # noqa: E402
from PySide6.QtWidgets import QApplication  # noqa: E402

from main import EchoOverlayWindow  # noqa: E402


ULONG_PTR = getattr(wintypes, "ULONG_PTR", ctypes.c_size_t)


class MOUSEINPUT(ctypes.Structure):
    _fields_ = [
        ("dx", wintypes.LONG),
        ("dy", wintypes.LONG),
        ("mouseData", wintypes.DWORD),
        ("dwFlags", wintypes.DWORD),
        ("time", wintypes.DWORD),
        ("dwExtraInfo", ULONG_PTR),
    ]


class KEYBDINPUT(ctypes.Structure):
    _fields_ = [
        ("wVk", wintypes.WORD),
        ("wScan", wintypes.WORD),
        ("dwFlags", wintypes.DWORD),
        ("time", wintypes.DWORD),
        ("dwExtraInfo", ULONG_PTR),
    ]


class HARDWAREINPUT(ctypes.Structure):
    _fields_ = [
        ("uMsg", wintypes.DWORD),
        ("wParamL", wintypes.WORD),
        ("wParamH", wintypes.WORD),
    ]


class INPUTUNION(ctypes.Union):
    _fields_ = [("mi", MOUSEINPUT), ("ki", KEYBDINPUT), ("hi", HARDWAREINPUT)]


class INPUT(ctypes.Structure):
    _anonymous_ = ("u",)
    _fields_ = [("type", wintypes.DWORD), ("u", INPUTUNION)]


user32 = ctypes.WinDLL("user32", use_last_error=True)
user32.SetCursorPos.argtypes = [ctypes.c_int, ctypes.c_int]
user32.SetCursorPos.restype = wintypes.BOOL
user32.SendInput.argtypes = [wintypes.UINT, ctypes.POINTER(INPUT), ctypes.c_int]
user32.SendInput.restype = wintypes.UINT


app = QApplication(sys.argv)
app.setQuitOnLastWindowClosed(False)
window = EchoOverlayWindow()
failures = []


def pump_events():
    app.processEvents()
    time.sleep(0.02)


def wait_until(predicate, description, timeout=15.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        pump_events()
        if predicate():
            return
    raise AssertionError(f"Timed out waiting for: {description}")


def eval_js(script, timeout=5.0):
    result = []
    window.view.page().runJavaScript(script, lambda value: result.append(value))
    wait_until(lambda: bool(result), f"JavaScript callback: {script[:70]}", timeout)
    return result[0]


def js_bool(script):
    return eval_js(script) is True


def set_cursor_to_view_css(css_x, css_y):
    viewport = json.loads(eval_js("JSON.stringify({w: innerWidth, h: innerHeight})"))
    local_x = round(css_x * window.view.width() / viewport["w"])
    local_y = round(css_y * window.view.height() / viewport["h"])
    global_pos = window.view.mapToGlobal(QPoint(local_x, local_y))
    dpr = float(window.devicePixelRatioF())
    px, py = round(global_pos.x() * dpr), round(global_pos.y() * dpr)
    ctypes.set_last_error(0)
    if not user32.SetCursorPos(px, py):
        raise ctypes.WinError(ctypes.get_last_error())
    return (px, py)


def send_left_click():
    events = (INPUT * 2)()
    events[0].type = 0  # INPUT_MOUSE
    events[0].mi.dwFlags = 0x0002  # MOUSEEVENTF_LEFTDOWN
    events[1].type = 0
    events[1].mi.dwFlags = 0x0004  # MOUSEEVENTF_LEFTUP
    sent = user32.SendInput(2, events, ctypes.sizeof(INPUT))
    if sent != 2:
        raise ctypes.WinError(ctypes.get_last_error())


def send_mouse_wheel(delta):
    event = INPUT()
    event.type = 0  # INPUT_MOUSE
    event.mi.mouseData = ctypes.c_uint32(delta).value
    event.mi.dwFlags = 0x0800  # MOUSEEVENTF_WHEEL
    sent = user32.SendInput(1, ctypes.byref(event), ctypes.sizeof(INPUT))
    if sent != 1:
        raise ctypes.WinError(ctypes.get_last_error())


def element_center(element_id):
    script = (
        "(() => { const e=document.getElementById(" + json.dumps(element_id) + ");"
        "if(!e) return null; const r=e.getBoundingClientRect();"
        "return JSON.stringify({x:r.left+r.width/2,y:r.top+r.height/2,w:r.width,h:r.height}); })()"
    )
    value = eval_js(script)
    if not isinstance(value, str):
        raise AssertionError(f"Element not found: {element_id}")
    rect = json.loads(value)
    if rect["w"] <= 0 or rect["h"] <= 0:
        raise AssertionError(f"Element is not visible: {element_id} ({rect})")
    return rect["x"], rect["y"]


def click_element(element_id):
    x, y = element_center(element_id)
    set_cursor_to_view_css(x, y)
    wait_until(
        lambda: window._click_through is False,
        f"overlay hit-test to accept click on {element_id}",
        timeout=5.0,
    )
    send_left_click()


def cursor_matches_last_position():
    raw = eval_js("window.echoGetPointer ? window.echoGetPointer() : null")
    if not isinstance(raw, str) or window._last_cursor is None:
        return False
    point = json.loads(raw)
    return (
        abs(point["x"] - window._last_cursor[0]) <= 1
        and abs(point["y"] - window._last_cursor[1]) <= 1
    )


def run_smoke():
    wait_until(lambda: window._page_loaded, "local WebEngine page load")
    wait_until(lambda: window._bridge_ready, "WebChannel initialization", timeout=10.0)
    assert window.view.hasMouseTracking(), "QWebEngineView mouse tracking is disabled"
    wait_until(lambda: window._hit_payload_received, "direct hitbox query response", timeout=10.0)
    channel_deadline = time.monotonic() + 2.0
    while not window._bridge_ready and time.monotonic() < channel_deadline:
        pump_events()
    diagnostic = eval_js(
        "JSON.stringify({qt:typeof window.qt, "
        "transport:!!(window.qt&&window.qt.webChannelTransport), "
        "QWebChannel:typeof QWebChannel})"
    )
    print(
        f"INFO: bridge_ready={window._bridge_ready}; webchannel={diagnostic}",
        flush=True,
    )
    wait_until(
        lambda: js_bool("document.getElementById('miniBar').classList.contains('show')"),
        "visible menu controls",
        timeout=10.0,
    )
    wait_until(
        lambda: js_bool("document.getElementById('chatPanel').classList.contains('open')"),
        "visible chat controls",
        timeout=10.0,
    )

    scroll_style = eval_js(
        "(() => { const e=document.getElementById('chatMsgs'); const s=getComputedStyle(e);"
        "const w=getComputedStyle(e,'::-webkit-scrollbar');"
        "return JSON.stringify({overflow:s.overflowY, hidden:s.scrollbarWidth==='none' || w.display==='none' || w.width==='0px'}); })()"
    )
    scroll_style = json.loads(scroll_style)
    assert scroll_style["overflow"] == "auto", f"chat message wheel scrolling is disabled: {scroll_style}"
    assert scroll_style["hidden"], f"chat scrollbar is still visible: {scroll_style}"
    eval_js(
        "(() => { const e=document.getElementById('chatMsgs'); window.__scrollSmokeHTML=e.innerHTML;"
        "for(let i=0;i<30;i++){const m=document.createElement('div');m.className='msg msg-echo';"
        "m.textContent='wheel scroll test '+i;e.appendChild(m);}e.scrollTop=0;return true; })()"
    )
    scroll_x, scroll_y = element_center("chatMsgs")
    set_cursor_to_view_css(scroll_x, scroll_y)
    wait_until(lambda: window._click_through is False, "chat scroll area to accept mouse wheel")
    send_mouse_wheel(-120)
    wait_until(
        lambda: js_bool("document.getElementById('chatMsgs').scrollTop > 0"),
        "mouse wheel scrolls chat messages with hidden scrollbar",
    )
    eval_js(
        "(() => { const e=document.getElementById('chatMsgs');e.innerHTML=window.__scrollSmokeHTML;"
        "delete window.__scrollSmokeHTML;return true; })()"
    )

    # Exercise both cursor routes: Qt WebChannel and the direct no-channel fallback.
    pointer_before = eval_js("window.echoGetPointer()")
    pointer_before = json.loads(pointer_before)
    css_x = min(max(pointer_before["x"] + 35, 50), window.view.width() - 50)
    css_y = min(max(pointer_before["y"] + 25, 50), window.view.height() - 50)
    if window._bridge_ready:
        set_cursor_to_view_css(css_x, css_y)
        wait_until(lambda: cursor_matches_last_position(), "cursor update through WebChannel", timeout=5.0)

    window._bridge_ready = False
    set_cursor_to_view_css(css_x + 35, css_y + 25)
    wait_until(lambda: cursor_matches_last_position(), "cursor update without WebChannel", timeout=5.0)

    # Exercise actual overlay hit-testing and a physical click on Settings.
    click_element("btnCfg")
    wait_until(
        lambda: js_bool("document.getElementById('cfgBox').classList.contains('open')"),
        "Ayar button opens settings",
    )
    click_element("btnCfg")
    wait_until(
        lambda: js_bool("!document.getElementById('cfgBox').classList.contains('open')"),
        "Ayar button closes settings",
    )

    # Open chat, then use Gizle to close the chat/settings panel.
    click_element("btnOpenChat")
    wait_until(
        lambda: js_bool("document.getElementById('chatPanel').classList.contains('open')"),
        "Sohbet button opens chat",
    )
    click_element("btnHide")
    wait_until(
        lambda: js_bool(
            "!document.getElementById('chatPanel').classList.contains('open') && "
            "!document.getElementById('cfgBox').classList.contains('open')"
        ),
        "Gizle button closes panels",
    )

    # The X control uses window.close(); Qt must route windowCloseRequested to the app.
    click_element("btnQuitBar")


try:
    def scheduled_smoke():
        try:
            run_smoke()
        except Exception as exc:
            failures.append(exc)
            print(f"FAIL: {type(exc).__name__}: {exc}", flush=True)
            app.exit(1)

    QTimer.singleShot(0, scheduled_smoke)
    QTimer.singleShot(90_000, lambda: app.exit(2))
    exit_code = app.exec()
except Exception as exc:
    failures.append(exc)
    print(f"FAIL: {type(exc).__name__}: {exc}", flush=True)
    exit_code = 1

if failures:
    raise failures[0]
if exit_code != 0:
    raise SystemExit(exit_code)
print("PASS: real cursor movement, WebChannel and fallback, Ayar, Gizle, and X", flush=True)

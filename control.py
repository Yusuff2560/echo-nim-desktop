"""Echo'nun Windows ekran/klavye/fare kontrol katmanı.

Saf ctypes (SendInput) kullanır: ek bağımlılık yok, gecikme yok.
Tüm koordinatlar fiziksel ekran pikselidir (Qt 6 süreci per-monitor DPI aware).
"""

import base64
import ctypes
import io
import os
import re
import subprocess
import sys
import time
import webbrowser

IS_WIN = sys.platform == "win32"

if IS_WIN:
    from ctypes import wintypes

    user32 = ctypes.WinDLL("user32", use_last_error=True)
    ULONG_PTR = getattr(wintypes, "ULONG_PTR", ctypes.c_size_t)

    class MOUSEINPUT(ctypes.Structure):
        _fields_ = [
            ("dx", wintypes.LONG), ("dy", wintypes.LONG), ("mouseData", wintypes.DWORD),
            ("dwFlags", wintypes.DWORD), ("time", wintypes.DWORD), ("dwExtraInfo", ULONG_PTR),
        ]

    class KEYBDINPUT(ctypes.Structure):
        _fields_ = [
            ("wVk", wintypes.WORD), ("wScan", wintypes.WORD), ("dwFlags", wintypes.DWORD),
            ("time", wintypes.DWORD), ("dwExtraInfo", ULONG_PTR),
        ]

    class HARDWAREINPUT(ctypes.Structure):
        _fields_ = [("uMsg", wintypes.DWORD), ("wParamL", wintypes.WORD), ("wParamH", wintypes.WORD)]

    class INPUTUNION(ctypes.Union):
        _fields_ = [("mi", MOUSEINPUT), ("ki", KEYBDINPUT), ("hi", HARDWAREINPUT)]

    class INPUT(ctypes.Structure):
        _anonymous_ = ("u",)
        _fields_ = [("type", wintypes.DWORD), ("u", INPUTUNION)]

    user32.SendInput.argtypes = [wintypes.UINT, ctypes.POINTER(INPUT), ctypes.c_int]
    user32.SendInput.restype = wintypes.UINT
    user32.SetCursorPos.argtypes = [ctypes.c_int, ctypes.c_int]
    user32.GetForegroundWindow.restype = wintypes.HWND
    user32.GetWindowTextLengthW.argtypes = [wintypes.HWND]
    user32.GetWindowTextW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
    user32.IsWindowVisible.argtypes = [wintypes.HWND]
    user32.GetAsyncKeyState.argtypes = [ctypes.c_int]
    user32.GetAsyncKeyState.restype = ctypes.c_short
    user32.SetForegroundWindow.argtypes = [wintypes.HWND]
    user32.ShowWindow.argtypes = [wintypes.HWND, ctypes.c_int]
    user32.IsIconic.argtypes = [wintypes.HWND]
    user32.GetWindowLongW.argtypes = [wintypes.HWND, ctypes.c_int]
    user32.GetWindowLongW.restype = ctypes.c_long
    user32.GetSystemMetrics.argtypes = [ctypes.c_int]

INPUT_MOUSE, INPUT_KEYBOARD = 0, 1
KEYEVENTF_EXTENDEDKEY, KEYEVENTF_KEYUP, KEYEVENTF_UNICODE = 0x0001, 0x0002, 0x0004
MOUSE_FLAGS = {
    "left": (0x0002, 0x0004),
    "right": (0x0008, 0x0010),
    "middle": (0x0020, 0x0040),
}
MOUSEEVENTF_WHEEL, MOUSEEVENTF_HWHEEL = 0x0800, 0x1000

VK = {
    "ctrl": 0x11, "control": 0x11, "ctl": 0x11, "shift": 0x10, "alt": 0x12, "altgr": 0xA5,
    "win": 0x5B, "windows": 0x5B, "cmd": 0x5B, "super": 0x5B, "meta": 0x5B,
    "enter": 0x0D, "return": 0x0D, "tab": 0x09, "esc": 0x1B, "escape": 0x1B,
    "space": 0x20, "backspace": 0x08, "delete": 0x2E, "del": 0x2E, "insert": 0x2D,
    "home": 0x24, "end": 0x23, "pageup": 0x21, "pgup": 0x21, "pagedown": 0x22, "pgdn": 0x22,
    "up": 0x26, "down": 0x28, "left": 0x25, "right": 0x27,
    "capslock": 0x14, "printscreen": 0x2C, "prtsc": 0x2C, "menu": 0x5D, "apps": 0x5D,
    "volume_up": 0xAF, "volumeup": 0xAF, "volume_down": 0xAE, "volumedown": 0xAE,
    "volume_mute": 0xAD, "mute": 0xAD, "play_pause": 0xB3, "playpause": 0xB3,
    "next_track": 0xB0, "nexttrack": 0xB0, "prev_track": 0xB1, "prevtrack": 0xB1,
    "media_stop": 0xB2,
}
for _i in range(1, 25):
    VK[f"f{_i}"] = 0x6F + _i
EXTENDED_VKS = {0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5D, 0xA5,
                0xAD, 0xAE, 0xAF, 0xB0, 0xB1, 0xB2, 0xB3}
MODIFIERS = {0x10, 0x11, 0x12, 0x5B, 0xA5}

VK_ESCAPE = 0x1B


def _send(inputs):
    if not IS_WIN or not inputs:
        return
    arr = (INPUT * len(inputs))(*inputs)
    user32.SendInput(len(inputs), arr, ctypes.sizeof(INPUT))


def _key_input(vk, up=False):
    ev = INPUT()
    ev.type = INPUT_KEYBOARD
    ev.ki.wVk = vk
    flags = KEYEVENTF_KEYUP if up else 0
    if vk in EXTENDED_VKS:
        flags |= KEYEVENTF_EXTENDEDKEY
    ev.ki.dwFlags = flags
    return ev


def _unicode_input(code_unit, up=False):
    ev = INPUT()
    ev.type = INPUT_KEYBOARD
    ev.ki.wVk = 0
    ev.ki.wScan = code_unit
    ev.ki.dwFlags = KEYEVENTF_UNICODE | (KEYEVENTF_KEYUP if up else 0)
    return ev


def _mouse_input(flags, data=0):
    ev = INPUT()
    ev.type = INPUT_MOUSE
    ev.mi.dwFlags = flags
    ev.mi.mouseData = ctypes.c_uint32(data).value if IS_WIN else data
    return ev


def parse_keys(combo: str):
    """'ctrl+shift+esc' -> [vk, ...]. Tek karakterler (a-z, 0-9) de desteklenir."""
    keys = []
    for raw in re.split(r"\s*\+\s*", str(combo or "").strip().lower()):
        if not raw:
            continue
        if raw in VK:
            keys.append(VK[raw])
        elif len(raw) == 1 and raw.isalnum() and raw.isascii():
            keys.append(ord(raw.upper()))
        else:
            raise ValueError(f"Bilinmeyen tuş: {raw}")
    if not keys:
        raise ValueError("Boş tuş kombinasyonu")
    return keys


# ----------------------------------------------------------------- input
def move(x, y):
    if IS_WIN:
        user32.SetCursorPos(int(x), int(y))


def click(x, y, button="left", count=1):
    down, up = MOUSE_FLAGS.get(button, MOUSE_FLAGS["left"])
    move(x, y)
    time.sleep(0.02)
    seq = []
    for _ in range(max(1, int(count))):
        seq += [_mouse_input(down), _mouse_input(up)]
    _send(seq)


def drag(x1, y1, x2, y2, steps=18):
    down, up = MOUSE_FLAGS["left"]
    move(x1, y1)
    time.sleep(0.03)
    _send([_mouse_input(down)])
    for i in range(1, steps + 1):
        move(x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps)
        time.sleep(0.01)
    _send([_mouse_input(up)])


def scroll(x, y, amount):
    """amount > 0 aşağı, < 0 yukarı (tık sayısı)."""
    if x is not None and y is not None:
        move(x, y)
    _send([_mouse_input(MOUSEEVENTF_WHEEL, int(-amount * 120))])


def hotkey(combo: str):
    keys = parse_keys(combo)
    downs = [_key_input(k) for k in keys]
    ups = [_key_input(k, up=True) for k in reversed(keys)]
    _send(downs + ups)


def type_text(text: str):
    text = str(text or "").replace("\r\n", "\n")
    seq = []
    for ch in text:
        if ch == "\n":
            seq += [_key_input(0x0D), _key_input(0x0D, up=True)]
            continue
        if ch == "\t":
            seq += [_key_input(0x09), _key_input(0x09, up=True)]
            continue
        data = ch.encode("utf-16-le")
        for i in range(0, len(data), 2):
            unit = int.from_bytes(data[i:i + 2], "little")
            seq += [_unicode_input(unit), _unicode_input(unit, up=True)]
    # Büyük partiler bazı uygulamalarda karakter düşürür; 40 olaylık dilimler halinde gönder.
    for i in range(0, len(seq), 40):
        _send(seq[i:i + 40])
        time.sleep(0.004)


def open_target(target: str):
    target = str(target or "").strip()
    if not target:
        raise ValueError("Açılacak hedef boş")
    if re.match(r"^(https?://|www\.)", target, re.I):
        webbrowser.open(target if "://" in target else "https://" + target)
        return
    if IS_WIN:
        try:
            os.startfile(target)  # ms-settings:, dosya yolları, notepad, calc ...
            return
        except OSError:
            pass
        subprocess.Popen(
            ["cmd", "/c", "start", "", target],
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
    else:
        subprocess.Popen(["xdg-open", target])


def escape_pressed() -> bool:
    if not IS_WIN:
        return False
    return bool(user32.GetAsyncKeyState(VK_ESCAPE) & 0x8000)


# ----------------------------------------------------------------- windows
def _window_title(hwnd) -> str:
    length = user32.GetWindowTextLengthW(hwnd)
    if length <= 0:
        return ""
    buf = ctypes.create_unicode_buffer(length + 1)
    user32.GetWindowTextW(hwnd, buf, length + 1)
    return buf.value


def list_windows(exclude_hwnd=None, limit=14):
    """Z-sırasına göre (üstten alta) görünür, başlıklı üst seviye pencereler."""
    if not IS_WIN:
        return []
    result = []
    WS_EX_TOOLWINDOW = 0x00000080
    ignore = {"Program Manager", "Windows Input Experience", "Settings", ""}

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def cb(hwnd, _lparam):
        if exclude_hwnd and int(hwnd or 0) == int(exclude_hwnd):
            return True
        if not user32.IsWindowVisible(hwnd):
            return True
        if user32.GetWindowLongW(hwnd, -20) & WS_EX_TOOLWINDOW:
            return True
        title = _window_title(hwnd)
        if title in ignore:
            return True
        result.append({"hwnd": int(hwnd), "title": title[:90], "minimized": bool(user32.IsIconic(hwnd))})
        return len(result) < limit

    user32.EnumWindows(cb, 0)
    return result


def foreground_title() -> str:
    if not IS_WIN:
        return ""
    return _window_title(user32.GetForegroundWindow())


def focus_window(hwnd) -> bool:
    if not IS_WIN or not hwnd:
        return False
    if user32.IsIconic(hwnd):
        user32.ShowWindow(hwnd, 9)  # SW_RESTORE
    # Alt tuşu dokunuşu, SetForegroundWindow kısıtlamasını güvenle aşmanın belgelenmiş yoludur.
    _send([_key_input(0x12), _key_input(0x12, up=True)])
    return bool(user32.SetForegroundWindow(hwnd))


def focus_window_by_title(fragment: str, exclude_hwnd=None) -> str:
    frag = str(fragment or "").lower().strip()
    if not frag:
        raise ValueError("Pencere başlığı boş")
    for win in list_windows(exclude_hwnd, limit=40):
        if frag in win["title"].lower():
            focus_window(win["hwnd"])
            return win["title"]
    raise ValueError(f"'{fragment}' başlıklı pencere bulunamadı")


def focus_previous_window(exclude_hwnd) -> str:
    """Echo'ya yazarken klavye odağı Echo'dadır; işe başlamadan önce kullanıcının penceresine dön."""
    for win in list_windows(exclude_hwnd, limit=10):
        if not win["minimized"]:
            focus_window(win["hwnd"])
            return win["title"]
    return ""


def cursor_pos():
    if not IS_WIN:
        return (0, 0)
    pt = wintypes.POINT()
    user32.GetCursorPos(ctypes.byref(pt))
    return (pt.x, pt.y)


def exclude_from_capture(hwnd) -> bool:
    """Echo penceresini ekran görüntülerinden gizle (Windows 10 2004+)."""
    if not IS_WIN or not hwnd:
        return False
    try:
        return bool(user32.SetWindowDisplayAffinity(wintypes.HWND(int(hwnd)), 0x11))
    except Exception:
        return False


# ----------------------------------------------------------------- screen
GRID_STEP = 100


def capture_screen(max_width=1600, grid=True, quality=80):
    """Birincil ekranı yakalar, ölçekler ve hafif koordinat ızgarası çizer.

    Döner: dict(b64, img_w, img_h, screen_w, screen_h, scale)
    scale: görüntü pikseli * scale = fiziksel ekran pikseli
    """
    from PIL import ImageGrab

    img = ImageGrab.grab(all_screens=False).convert("RGB")
    screen_w, screen_h = img.size
    if screen_w > max_width:
        ratio = max_width / screen_w
        img = img.resize((max_width, max(1, round(screen_h * ratio))))
    img_w, img_h = img.size
    if grid:
        draw_grid(img)
    buf = io.BytesIO()
    img.save(buf, format="JPEG", quality=quality)
    return {
        "b64": base64.b64encode(buf.getvalue()).decode("ascii"),
        "img_w": img_w,
        "img_h": img_h,
        "screen_w": screen_w,
        "screen_h": screen_h,
        "scale": screen_w / img_w,
    }


def draw_grid(img, step=GRID_STEP):
    from PIL import ImageDraw

    draw = ImageDraw.Draw(img, "RGBA")
    w, h = img.size
    for x in range(step, w, step):
        draw.line([(x, 0), (x, h)], fill=(0, 200, 255, 38), width=1)
        draw.rectangle([x + 1, 0, x + 27, 11], fill=(0, 0, 0, 150))
        draw.text((x + 3, 0), str(x), fill=(120, 230, 255, 255))
    for y in range(step, h, step):
        draw.line([(0, y), (w, y)], fill=(0, 200, 255, 38), width=1)
        draw.rectangle([0, y + 1, 26, y + 12], fill=(0, 0, 0, 150))
        draw.text((2, y + 1), str(y), fill=(120, 230, 255, 255))
    return img


def to_screen(x, y, shot):
    """Görüntü koordinatını fiziksel ekran pikseline çevirir ve ekrana sığdırır."""
    sx = round(float(x) * shot["scale"])
    sy = round(float(y) * shot["scale"])
    sx = min(max(sx, 0), shot["screen_w"] - 1)
    sy = min(max(sy, 0), shot["screen_h"] - 1)
    return sx, sy

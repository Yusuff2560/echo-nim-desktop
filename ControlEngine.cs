using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace EchoApp;

public sealed record ScreenShot(
    string Base64,
    int ImgWidth,
    int ImgHeight,
    int ScreenWidth,
    int ScreenHeight,
    double Scale,
    ulong VisualHash = 0);

public sealed record WindowEntry(IntPtr Hwnd, string Title, bool Minimized);

/// <summary>
/// Native Win32 input, window management, and high-DPI screen capture with 100px coordinate grid.
/// </summary>
public static class ControlEngine
{
    public const int GridStep = 100;
    private const int INPUT_MOUSE = 0;
    private const int INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    private const int VK_ESCAPE = 0x1B;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private static readonly Dictionary<string, ushort> VkMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["ctl"] = 0x11,
        ["shift"] = 0x10, ["alt"] = 0x12, ["altgr"] = 0xA5,
        ["win"] = 0x5B, ["windows"] = 0x5B, ["cmd"] = 0x5B, ["super"] = 0x5B, ["meta"] = 0x5B,
        ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B,
        ["space"] = 0x20, ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D,
        ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pgup"] = 0x21, ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["capslock"] = 0x14, ["printscreen"] = 0x2C, ["prtsc"] = 0x2C, ["menu"] = 0x5D, ["apps"] = 0x5D,
        ["volume_up"] = 0xAF, ["volumeup"] = 0xAF,
        ["volume_down"] = 0xAE, ["volumedown"] = 0xAE,
        ["volume_mute"] = 0xAD, ["mute"] = 0xAD,
        ["play_pause"] = 0xB3, ["playpause"] = 0xB3,
        ["next_track"] = 0xB0, ["nexttrack"] = 0xB0,
        ["prev_track"] = 0xB1, ["prevtrack"] = 0xB1,
        ["media_stop"] = 0xB2,
    };

    private static readonly HashSet<ushort> ExtendedVks =
    [
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E,
        0x5B, 0x5D, 0xA5, 0xAD, 0xAE, 0xAF, 0xB0, 0xB1, 0xB2, 0xB3
    ];

    static ControlEngine()
    {
        for (int i = 1; i <= 24; i++)
            VkMap[$"f{i}"] = (ushort)(0x6F + i);
    }

    public static ushort[] ParseKeys(string combo)
    {
        if (string.IsNullOrWhiteSpace(combo))
            throw new ArgumentException("Boş tuş kombinasyonu");

        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var list = new List<ushort>(parts.Length);
        foreach (var raw in parts)
        {
            if (VkMap.TryGetValue(raw, out ushort vk))
                list.Add(vk);
            else if (raw.Length == 1 && char.IsAsciiLetterOrDigit(raw[0]))
                list.Add((ushort)char.ToUpperInvariant(raw[0]));
            else
                throw new ArgumentException($"Bilinmeyen tuş: {raw}");
        }
        if (list.Count == 0)
            throw new ArgumentException("Boş tuş kombinasyonu");
        return list.ToArray();
    }

    private static void Send(params INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static INPUT KeyEvent(ushort vk, bool up = false)
    {
        uint flags = up ? KEYEVENTF_KEYUP : 0u;
        if (ExtendedVks.Contains(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = flags } }
        };
    }

    private static INPUT UnicodeEvent(ushort unit, bool up = false) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = 0,
                wScan = unit,
                dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0u)
            }
        }
    };

    private static INPUT MouseEvent(uint flags, int wheelData = 0) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion
        {
            mi = new MOUSEINPUT { dwFlags = flags, mouseData = unchecked((uint)wheelData) }
        }
    };

    public static void Move(int x, int y) => SetCursorPos(x, y);

    public static void Click(int x, int y, string button = "left", int count = 1)
    {
        (uint down, uint up) = button.ToLowerInvariant() switch
        {
            "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        };
        SetCursorPos(x, y);
        Thread.Sleep(18);
        var list = new List<INPUT>(Math.Max(1, count) * 2);
        for (int i = 0; i < Math.Max(1, count); i++)
        {
            list.Add(MouseEvent(down));
            list.Add(MouseEvent(up));
        }
        Send(list.ToArray());
    }

    public static void Drag(int x1, int y1, int x2, int y2, int steps = 16)
    {
        SetCursorPos(x1, y1);
        Thread.Sleep(25);
        Send(MouseEvent(MOUSEEVENTF_LEFTDOWN));
        for (int i = 1; i <= steps; i++)
        {
            int nx = x1 + (x2 - x1) * i / steps;
            int ny = y1 + (y2 - y1) * i / steps;
            SetCursorPos(nx, ny);
            Thread.Sleep(10);
        }
        Send(MouseEvent(MOUSEEVENTF_LEFTUP));
    }

    public static void Scroll(int x, int y, double amount)
    {
        SetCursorPos(x, y);
        int delta = (int)Math.Round(-amount * 120.0);
        Send(MouseEvent(MOUSEEVENTF_WHEEL, delta));
    }

    public static void Hotkey(string combo)
    {
        ushort[] keys = ParseKeys(combo);
        var events = new List<INPUT>(keys.Length * 2);
        foreach (ushort k in keys) events.Add(KeyEvent(k, up: false));
        for (int i = keys.Length - 1; i >= 0; i--) events.Add(KeyEvent(keys[i], up: true));
        Send(events.ToArray());
    }

    public static void TypeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        text = text.Replace("\r\n", "\n");
        var batch = new List<INPUT>(48);
        foreach (char ch in text)
        {
            if (ch == '\n')
            {
                batch.Add(KeyEvent(0x0D, false));
                batch.Add(KeyEvent(0x0D, true));
            }
            else if (ch == '\t')
            {
                batch.Add(KeyEvent(0x09, false));
                batch.Add(KeyEvent(0x09, true));
            }
            else
            {
                batch.Add(UnicodeEvent(ch, false));
                batch.Add(UnicodeEvent(ch, true));
            }

            if (batch.Count >= 40)
            {
                Send(batch.ToArray());
                batch.Clear();
                Thread.Sleep(4);
            }
        }
        if (batch.Count > 0) Send(batch.ToArray());
    }

    public static void OpenTarget(string target)
    {
        target = (target ?? "").Trim();
        if (string.IsNullOrEmpty(target))
            throw new ArgumentException("Açılacak hedef boş");

        if (target.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            target = "https://" + target;

        // Bilinen yaygın takma adlar
        string normalized = target.ToLowerInvariant() switch
        {
            "google chrome" or "chrome.exe" => "chrome",
            "microsoft edge" or "edge" => "msedge",
            "hesap makinesi" or "calculator" => "calc",
            "not defteri" => "notepad",
            "görev yöneticisi" or "task manager" => "taskmgr",
            "dosya gezgini" or "file explorer" => "explorer",
            "ayarlar" or "settings" => "ms-settings:",
            _ => target
        };

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = normalized,
                UseShellExecute = true
            });
        }
        catch
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c start \"\" \"{normalized}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
    }

    public static bool EscapePressed() => (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0;

    public static (int X, int Y) GetCursorPosition()
    {
        GetCursorPos(out POINT pt);
        return (pt.X, pt.Y);
    }

    public static string GetWindowTitle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 1);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string ForegroundTitle() => GetWindowTitle(GetForegroundWindow());

    public static List<WindowEntry> ListWindows(IntPtr excludeHwnd = default, int limit = 16)
    {
        var list = new List<WindowEntry>();
        var ignore = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "", "Program Manager", "Windows Input Experience", "Microsoft Text Input Application"
        };

        EnumWindows((hwnd, _) =>
        {
            if (excludeHwnd != IntPtr.Zero && hwnd == excludeHwnd) return true;
            if (!IsWindowVisible(hwnd)) return true;
            if ((GetWindowLongW(hwnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            string title = GetWindowTitle(hwnd).Trim();
            if (ignore.Contains(title)) return true;
            if (title.Length > 95) title = title[..95];
            list.Add(new WindowEntry(hwnd, title, IsIconic(hwnd)));
            return list.Count < limit;
        }, IntPtr.Zero);

        return list;
    }

    public static bool FocusWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9); // SW_RESTORE
        // Alt tap allows SetForegroundWindow reliably
        Send(KeyEvent(0x12, false), KeyEvent(0x12, true));
        return SetForegroundWindow(hwnd);
    }

    public static string FocusWindowByTitle(string fragment, IntPtr excludeHwnd = default)
    {
        string frag = (fragment ?? "").Trim();
        if (string.IsNullOrEmpty(frag)) throw new ArgumentException("Pencere başlığı boş");
        foreach (var w in ListWindows(excludeHwnd, 40))
        {
            if (w.Title.Contains(frag, StringComparison.OrdinalIgnoreCase))
            {
                FocusWindow(w.Hwnd);
                return w.Title;
            }
        }
        throw new InvalidOperationException($"'{frag}' başlıklı açık pencere bulunamadı");
    }

    public static string WindowOperation(string titleFragment, string op, IntPtr excludeHwnd = default)
    {
        WindowEntry? target = null;
        if (string.IsNullOrWhiteSpace(titleFragment))
        {
            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != excludeHwnd)
                target = new WindowEntry(fg, GetWindowTitle(fg), IsIconic(fg));
        }
        else
        {
            target = ListWindows(excludeHwnd, 40)
                .FirstOrDefault(w => w.Title.Contains(titleFragment.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        if (target is null) throw new InvalidOperationException("Hedef pencere bulunamadı");

        switch (op.ToLowerInvariant())
        {
            case "minimize": ShowWindow(target.Hwnd, 6); break;
            case "maximize": ShowWindow(target.Hwnd, 3); break;
            case "restore": ShowWindow(target.Hwnd, 9); break;
            case "close": PostMessageW(target.Hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero); break;
            case "snap_left":
                FocusWindow(target.Hwnd);
                Thread.Sleep(60);
                Hotkey("win+left");
                break;
            case "snap_right":
                FocusWindow(target.Hwnd);
                Thread.Sleep(60);
                Hotkey("win+right");
                break;
            default:
                FocusWindow(target.Hwnd);
                break;
        }
        return target.Title;
    }

    public static int CloseAppWindows(string appOrTitle, IntPtr excludeHwnd = default)
    {
        string q = (appOrTitle ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(q)) return 0;

        int closed = 0;
        string procAlias = q switch
        {
            "google chrome" or "chrome.exe" => "chrome",
            "microsoft edge" or "edge" => "msedge",
            "not defteri" => "notepad",
            "hesap makinesi" => "calculatorapp",
            _ => q.Replace(".exe", "")
        };

        // 1) Süreç adına göre ana pencereleri kapat
        try
        {
            foreach (var p in Process.GetProcessesByName(procAlias))
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero && p.MainWindowHandle != excludeHwnd)
                    {
                        if (p.CloseMainWindow()) closed++;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        // 2) Başlık eşleşmesine göre kalan görünür pencereleri kapat
        foreach (var w in ListWindows(excludeHwnd, 50))
        {
            if (w.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (procAlias == "chrome" && w.Title.Contains("Google Chrome", StringComparison.OrdinalIgnoreCase)))
            {
                PostMessageW(w.Hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
                closed++;
            }
        }
        return closed;
    }

    public static string FocusPreviousWindow(IntPtr excludeHwnd)
    {
        foreach (var w in ListWindows(excludeHwnd, 12))
        {
            if (!w.Minimized)
            {
                FocusWindow(w.Hwnd);
                return w.Title;
            }
        }
        return "";
    }

    public static bool ExcludeFromCapture(IntPtr hwnd, bool exclude = true)
    {
        if (hwnd == IntPtr.Zero) return false;
        try { return SetWindowDisplayAffinity(hwnd, exclude ? 0x00000011u : 0u); }
        catch { return false; }
    }

    public static (int X, int Y) ToScreen(double imgX, double imgY, ScreenShot? shot)
    {
        if (shot is null)
            return ((int)Math.Round(imgX), (int)Math.Round(imgY));
        int sx = (int)Math.Round(imgX * shot.Scale);
        int sy = (int)Math.Round(imgY * shot.Scale);
        sx = Math.Clamp(sx, 0, Math.Max(0, shot.ScreenWidth - 1));
        sy = Math.Clamp(sy, 0, Math.Max(0, shot.ScreenHeight - 1));
        return (sx, sy);
    }

    public static ScreenShot CaptureScreen(int maxWidth = 1440, bool drawGrid = true, long jpegQuality = 76)
    {
        int screenW = Math.Max(1, GetSystemMetrics(0)); // SM_CXSCREEN (physical pixels in PerMonitorV2)
        int screenH = Math.Max(1, GetSystemMetrics(1)); // SM_CYSCREEN

        using var raw = new Bitmap(screenW, screenH, PixelFormat.Format24bppRgb);
        using (var gRaw = Graphics.FromImage(raw))
        {
            gRaw.CopyFromScreen(0, 0, 0, 0, new Size(screenW, screenH), CopyPixelOperation.SourceCopy);
        }

        ulong vHash = ComputeVisualHash(raw);

        int imgW = screenW;
        int imgH = screenH;
        if (screenW > maxWidth)
        {
            double ratio = (double)maxWidth / screenW;
            imgW = maxWidth;
            imgH = Math.Max(1, (int)Math.Round(screenH * ratio));
        }

        using var canvas = imgW == screenW && imgH == screenH
            ? (Bitmap)raw.Clone()
            : new Bitmap(imgW, imgH, PixelFormat.Format24bppRgb);

        if (imgW != screenW || imgH != screenH)
        {
            using var gScale = Graphics.FromImage(canvas);
            gScale.InterpolationMode = InterpolationMode.Bilinear;
            gScale.CompositingQuality = CompositingQuality.HighSpeed;
            gScale.DrawImage(raw, 0, 0, imgW, imgH);
        }

        double scale = (double)screenW / imgW;
        if (drawGrid)
            DrawCoordinateOverlay(canvas, scale);

        using var ms = new MemoryStream(96 * 1024);
        var encoder = JpegEncoder;
        if (encoder is not null)
        {
            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, jpegQuality);
            canvas.Save(ms, encoder, ep);
        }
        else
        {
            canvas.Save(ms, ImageFormat.Jpeg);
        }

        return new ScreenShot(
            Convert.ToBase64String(ms.ToArray()),
            imgW,
            imgH,
            screenW,
            screenH,
            scale,
            vHash);
    }

    private static readonly ImageCodecInfo? JpegEncoder =
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private static ulong ComputeVisualHash(Bitmap bmp)
    {
        using var tiny = new Bitmap(8, 8, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(tiny))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(bmp, 0, 0, 8, 8);
        }
        int sum = 0;
        Span<int> lum = stackalloc int[64];
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                Color c = tiny.GetPixel(x, y);
                int v = (c.R * 3 + c.G * 4 + c.B) >> 3;
                lum[y * 8 + x] = v;
                sum += v;
            }
        }
        int avg = sum / 64;
        ulong hash = 0;
        for (int i = 0; i < 64; i++)
        {
            if (lum[i] >= avg) hash |= (1UL << i);
        }
        return hash;
    }

    private static void DrawCoordinateOverlay(Bitmap bmp, double scale)
    {
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var gridPen = new Pen(Color.FromArgb(46, 0, 210, 255), 1f);
        using var subPen = new Pen(Color.FromArgb(20, 0, 210, 255), 1f);
        using var tagBg = new SolidBrush(Color.FromArgb(175, 4, 10, 22));
        using var tagText = new SolidBrush(Color.FromArgb(245, 135, 232, 255));
        using var font = new Font("Consolas", 8f, FontStyle.Bold, GraphicsUnit.Pixel);

        int w = bmp.Width;
        int h = bmp.Height;

        for (int x = 50; x < w; x += 50)
        {
            bool major = x % GridStep == 0;
            g.DrawLine(major ? gridPen : subPen, x, 0, x, h);
            if (major)
            {
                string lbl = x.ToString();
                g.FillRectangle(tagBg, x + 1, 1, 28, 12);
                g.DrawString(lbl, font, tagText, x + 2, 1);
            }
        }

        for (int y = 50; y < h; y += 50)
        {
            bool major = y % GridStep == 0;
            g.DrawLine(major ? gridPen : subPen, 0, y, w, y);
            if (major)
            {
                string lbl = y.ToString();
                g.FillRectangle(tagBg, 1, y + 1, 28, 12);
                g.DrawString(lbl, font, tagText, 2, y + 1);
            }
        }

        // Mevcut fare konumunu kırmızı-mavi artı işareti olarak çiz (modelin imleci tam görmesi için)
        var (cx, cy) = GetCursorPosition();
        int ix = (int)Math.Round(cx / scale);
        int iy = (int)Math.Round(cy / scale);
        if (ix >= 0 && ix < w && iy >= 0 && iy < h)
        {
            using var curPen = new Pen(Color.FromArgb(220, 56, 189, 248), 2f);
            g.DrawEllipse(curPen, ix - 7, iy - 7, 14, 14);
        }
    }
}

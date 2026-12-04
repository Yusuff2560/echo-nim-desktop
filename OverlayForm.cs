using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace EchoApp;

public sealed class OverlayForm : Form
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 0xEC40;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint VK_SPACE = 0x20;
    private const int HitPadding = 6;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    public WebView2 WebView { get; }
    public AgentService Agent { get; } = new();
    public NotifyIcon? TrayIcon { get; set; }
    public bool PageReady { get; private set; }
    public bool HitRectsReceived { get; private set; }
    public bool IsClickThrough => _clickThrough == true;
    public (int X, int Y) LastCssCursor => _lastCssCursor;

    private readonly System.Windows.Forms.Timer _tickTimer;
    private readonly System.Windows.Forms.Timer _metricsTimer;
    private List<Rectangle> _hitRects = new();
    private (double Width, double Height) _hitViewport = (0, 0);
    private (int OriginX, int OriginY, int WidgetW, int WidgetH, double ViewW, double ViewH) _coordCache = (0, 0, 1, 1, 0, 0);
    private bool? _clickThrough;
    private bool _hitQueryPending;
    private bool _inputFailSafe;
    private int _tickCount;
    private int _pageLoadTick;
    private (int X, int Y) _lastCssCursor = (-1, -1);

    public OverlayForm()
    {
        Text = "Echo";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        Bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        BackColor = Color.Black;

        Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "0");

        WebView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.Transparent
        };
        Controls.Add(WebView);

        Agent.StepChanged += step => PostToUi(new { type = "agentStep", label = step });
        Agent.AuraChanged += active => PostToUi(new { type = "agentAura", active });
        Agent.CursorChanged += (active, x, y, click, label) =>
            PostToUi(new { type = "aiCursor", active, x, y, click, label });
        Agent.PopupRequested += (title, msg, secs) =>
            EchoPopupForm.ShowPopup(this, title, msg, secs);
        Agent.NotifyRequested += (title, msg) =>
        {
            BeginInvoke(() =>
            {
                try { TrayIcon?.ShowBalloonTip(3500, title, msg, ToolTipIcon.Info); } catch { }
            });
        };
        Agent.SelfControlRequested += op =>
        {
            BeginInvoke(() =>
            {
                if (op == "quit")
                {
                    var t = new System.Windows.Forms.Timer { Interval = 650 };
                    t.Tick += (_, _) => { t.Stop(); t.Dispose(); QuitApplication(); };
                    t.Start();
                }
                else
                {
                    PostToUi(new { type = "selfControl", op });
                }
            });
        };

        _tickTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _tickTimer.Tick += (_, _) => OnTick();

        _metricsTimer = new System.Windows.Forms.Timer { Interval = 2600 };
        _metricsTimer.Tick += (_, _) => PushTelemetry();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOREDIRECTIONBITMAP;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // DirectComposition + WS_EX_NOREDIRECTIONBITMAP: arka plan boyama yok (tam şeffaf alfa)
    }

    protected override async void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int cornerPref = 1; // DWMWCP_DONOTROUND (Windows 11 kenar çizgisini kapatır)
            DwmSetWindowAttribute(Handle, 33, ref cornerPref, sizeof(int));
        }
        catch { }

        try { RegisterHotKey(Handle, HOTKEY_ID, MOD_CONTROL | MOD_SHIFT, VK_SPACE); } catch { }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ECHO_NO_CAPTURE_AFFINITY")))
            ControlEngine.ExcludeFromCapture(Handle, true);

        IntPtr capturedHwnd = Handle;
        Agent.CustomScreenCapturer = () => CaptureWithoutSelf(capturedHwnd);
        AgentService.PreWarmConnection();

        SetClickThrough(true);
        await InitWebViewAsync();
    }

    private static ScreenShot CaptureWithoutSelf(IntPtr hwnd)
    {
        bool cloaked = false;
        try
        {
            if (hwnd != IntPtr.Zero)
            {
                int on = 1;
                if (DwmSetWindowAttribute(hwnd, 13 /* DWMWA_CLOAK */, ref on, sizeof(int)) == 0)
                {
                    cloaked = true;
                    DwmFlush();
                }
            }
            return ControlEngine.CaptureScreen(maxWidth: 1440, drawGrid: true, jpegQuality: 76);
        }
        finally
        {
            if (cloaked)
            {
                int off = 0;
                DwmSetWindowAttribute(hwnd, 13, ref off, sizeof(int));
            }
        }
    }

    private async Task InitWebViewAsync()
    {
        try
        {
            string userDataFolder = Path.Combine(EchoPaths.DataDir, "WebView2");
            Directory.CreateDirectory(userDataFolder);
            var opts = new CoreWebView2EnvironmentOptions("--disable-features=msSmartScreenProtection");
            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder, opts);
            await WebView.EnsureCoreWebView2Async(env);

            WebView.DefaultBackgroundColor = Color.Transparent;
            var settings = WebView.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsZoomControlEnabled = false;

            WebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            WebView.CoreWebView2.WindowCloseRequested += (_, _) => QuitApplication();
            WebView.CoreWebView2.NavigationCompleted += (_, args) =>
            {
                PageReady = args.IsSuccess;
                _pageLoadTick = _tickCount;
                EchoPaths.AppendLog($"WebView2 arayüzü yüklendi: {(args.IsSuccess ? "evet" : "hayır")}");
                if (!args.IsSuccess)
                {
                    _inputFailSafe = true;
                    SetClickThrough(false);
                }
            };

            string uiPath = ResolveUiHtmlPath();
            WebView.CoreWebView2.Navigate(new Uri(uiPath).AbsoluteUri);

            _tickTimer.Start();
            _metricsTimer.Start();
        }
        catch (Exception ex)
        {
            EchoPaths.AppendLog($"WebView2 başlatma hatası: {ex}");
            MessageBox.Show($"WebView2 başlatılamadı:\n{ex.Message}", "Echo Hatası", MessageBoxButtons.OK, MessageBoxIcon.Error);
            QuitApplication();
        }
    }

    private static string ResolveUiHtmlPath()
    {
        string nextToExe = Path.Combine(AppContext.BaseDirectory, "ui.html");
        if (File.Exists(nextToExe)) return nextToExe;
        string cwd = Path.Combine(Directory.GetCurrentDirectory(), "ui.html");
        return cwd;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID)
        {
            SummonChat();
            return;
        }
        base.WndProc(ref m);
    }

    public void SummonChat()
    {
        if (!Visible) Show();
        SetClickThrough(false);
        Activate();
        BringToFront();
        PostToUi(new { type = "openChat" });
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string action = root.TryGetProperty("action", out var aEl) ? (aEl.GetString() ?? "") : "";

            switch (action)
            {
                case "ready":
                {
                    bool isNew = EchoPaths.IsNewPc();
                    if (isNew) EchoPaths.AppendLog("Echo C# ilk kurulum: Yeni PC algılandı.");
                    var cfg = EchoPaths.LoadSettings();
                    var skills = SkillsRegistry.LoadAllSkills(EchoPaths.DataDir)
                        .Select(s => new { id = s.Id, title = s.Title, summary = s.Summary, custom = s.IsCustom })
                        .ToArray();
                    var m = SystemModule.GetQuickMetrics();
                    PostToUi(new
                    {
                        type = "initInfo",
                        isNewPc = isNew,
                        apiKey = cfg.ApiKey,
                        model = cfg.Model,
                        skills,
                        metrics = new { cpu = m.CpuPercent, ramPct = m.RamPercent, ramUsed = m.RamUsedGb, ramTotal = m.RamTotalGb, diskFree = m.DiskFreeGb }
                    });
                    break;
                }
                case "focusWindow":
                {
                    SetClickThrough(false);
                    ControlEngine.FocusWindow(Handle);
                    Activate();
                    break;
                }
                case "quitApp":
                {
                    QuitApplication();
                    break;
                }
                case "saveConfig":
                {
                    string key = root.TryGetProperty("apiKey", out var kEl) ? (kEl.GetString() ?? "") : "";
                    string model = root.TryGetProperty("model", out var mEl) ? (mEl.GetString() ?? "") : "";
                    try
                    {
                        EchoPaths.SaveSettings(key, model);
                        PostToUi(new { type = "configResult", ok = true, message = "NIM ayarları kaydedildi." });
                    }
                    catch (Exception ex)
                    {
                        PostToUi(new { type = "configResult", ok = false, message = $"Ayarlar kaydedilemedi: {ex.Message}" });
                    }
                    break;
                }
                case "clearHistory":
                {
                    Agent.ClearHistory();
                    break;
                }
                case "abortAgent":
                {
                    Agent.Abort();
                    break;
                }
                case "askNim":
                {
                    string text = root.TryGetProperty("text", out var tEl) ? (tEl.GetString() ?? "") : "";
                    string key = root.TryGetProperty("apiKey", out var kEl) ? (kEl.GetString() ?? "") : "";
                    string model = root.TryGetProperty("model", out var mEl) ? (mEl.GetString() ?? "") : "";
                    bool includeScreen = !root.TryGetProperty("includeScreen", out var sEl) || sEl.ValueKind != JsonValueKind.False;
                    IntPtr hwnd = Handle;
                    var reply = await Task.Run(() => Agent.AskAsync(text, key, model, includeScreen, hwnd, PhysicalToCss));
                    PostToUi(new
                    {
                        type = "aiResponse",
                        reply = reply.Reply,
                        state = reply.State,
                        shape = reply.Shape,
                        cmd = reply.Cmd,
                        badges = reply.ExecutedBadges
                    });
                    break;
                }
                case "runCommand":
                {
                    string cmd = root.TryGetProperty("cmd", out var cEl) ? (cEl.GetString() ?? "") : "";
                    var (ok, output) = await Agent.RunPowerShellAsync(cmd);
                    PostToUi(new { type = "cmdResult", ok, output });
                    break;
                }
                case "quickModule":
                {
                    string id = root.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
                    await HandleQuickModuleAsync(id);
                    break;
                }
                case "hitRects":
                {
                    if (root.TryGetProperty("payload", out var pEl) && pEl.ValueKind == JsonValueKind.String)
                        ApplyHitRectsJson(pEl.GetString() ?? "");
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            EchoPaths.AppendLog($"WebMessage hatası: {ex.Message}");
        }
    }

    private async Task HandleQuickModuleAsync(string id)
    {
        try
        {
            switch (id)
            {
                case "sys_report":
                {
                    string rep = await Task.Run(SystemModule.GetDetailedSystemReport);
                    PostToUi(new { type = "moduleMessage", text = rep, state = "finished" });
                    break;
                }
                case "screenshot":
                {
                    string path = await Task.Run(SystemModule.SaveCleanScreenshot);
                    PostToUi(new { type = "moduleMessage", text = $"Ekran görüntüsü kaydedildi:\n{path}", state = "finished" });
                    break;
                }
                case "open_skills":
                {
                    string dir = Path.Combine(EchoPaths.DataDir, "skills");
                    Directory.CreateDirectory(dir);
                    ControlEngine.OpenTarget(dir);
                    PostToUi(new { type = "moduleMessage", text = $"Özel skill klasörü açıldı:\n{dir}", state = "idle" });
                    break;
                }
                case "clean_temp":
                {
                    string msg = await Task.Run(() =>
                    {
                        int deleted = 0;
                        long bytes = 0;
                        var temp = new DirectoryInfo(Path.GetTempPath());
                        foreach (var f in temp.EnumerateFiles("*", new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true }))
                        {
                            try { long len = f.Length; f.Delete(); deleted++; bytes += len; } catch { }
                        }
                        double mb = Math.Round(bytes / (1024.0 * 1024.0), 1);
                        return $"Hızlı Temp temizliği tamamlandı: {deleted} geçici dosya ({mb} MB) silindi.";
                    });
                    PostToUi(new { type = "moduleMessage", text = msg, state = "finished" });
                    break;
                }
                case "mute_toggle":
                    ControlEngine.Hotkey("mute");
                    PostToUi(new { type = "moduleMessage", text = "Sistem sesi aç/kapat tetiklendi.", state = "idle" });
                    break;
                case "play_pause":
                    ControlEngine.Hotkey("play_pause");
                    PostToUi(new { type = "moduleMessage", text = "Medya oynat/duraklat tetiklendi.", state = "idle" });
                    break;
            }
        }
        catch (Exception ex)
        {
            PostToUi(new { type = "moduleMessage", text = $"Modül hatası: {ex.Message}", state = "blocked" });
        }
    }

    private void PushTelemetry()
    {
        if (!PageReady || WebView.CoreWebView2 is null) return;
        Task.Run(() =>
        {
            var m = SystemModule.GetQuickMetrics();
            BeginInvoke(() =>
            {
                PostToUi(new
                {
                    type = "telemetry",
                    cpu = m.CpuPercent,
                    ramPct = m.RamPercent,
                    ramUsed = m.RamUsedGb,
                    ramTotal = m.RamTotalGb,
                    diskFree = m.DiskFreeGb
                });
            });
        });
    }

    public void PostToUi(object payload)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => PostToUi(payload));
            return;
        }
        try
        {
            if (WebView.CoreWebView2 is not null)
                WebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
        }
        catch { }
    }

    public (int CssX, int CssY) PhysicalToCss(int sx, int sy)
    {
        var (ox, oy, ww, wh, vw, vh) = _coordCache;
        double lx = sx - ox;
        double ly = sy - oy;
        int cssX = vw > 0 ? (int)Math.Round(lx * vw / Math.Max(1, ww)) : (int)Math.Round(lx);
        int cssY = vh > 0 ? (int)Math.Round(ly * vh / Math.Max(1, wh)) : (int)Math.Round(ly);
        return (cssX, cssY);
    }

    private async void OnTick()
    {
        _tickCount++;
        if (PageReady && !_hitQueryPending && _tickCount % 16 == 0 && WebView.CoreWebView2 is not null)
        {
            _hitQueryPending = true;
            try
            {
                string raw = await WebView.CoreWebView2.ExecuteScriptAsync(
                    "typeof window.echoGetHitRects === 'function' ? window.echoGetHitRects() : null");
                _hitQueryPending = false;
                if (!string.IsNullOrEmpty(raw) && raw != "null")
                {
                    string? unquoted = JsonSerializer.Deserialize<string>(raw);
                    if (!string.IsNullOrEmpty(unquoted) && ApplyHitRectsJson(unquoted))
                    {
                        _inputFailSafe = false;
                        HitRectsReceived = true;
                    }
                }
            }
            catch
            {
                _hitQueryPending = false;
            }
        }

        Point screenPt = Cursor.Position;
        Point origin = WebView.PointToScreen(Point.Empty);
        int ww = Math.Max(1, WebView.Width);
        int wh = Math.Max(1, WebView.Height);
        var (vw, vh) = _hitViewport;
        _coordCache = (origin.X, origin.Y, ww, wh, vw, vh);

        int localX = screenPt.X - origin.X;
        int localY = screenPt.Y - origin.Y;
        int cssX = vw > 0 ? (int)Math.Round(localX * vw / ww) : localX;
        int cssY = vh > 0 ? (int)Math.Round(localY * vh / wh) : localY;

        if (Math.Abs(cssX - _lastCssCursor.X) >= 2 || Math.Abs(cssY - _lastCssCursor.Y) >= 2)
        {
            _lastCssCursor = (cssX, cssY);
            if (Visible && PageReady && WebView.CoreWebView2 is not null)
                PostToUi(new { type = "cursorMoved", x = cssX, y = cssY });
        }

        bool inside = _hitRects.Any(r => r.Contains(cssX, cssY));
        if (!inside && _clickThrough == false && MouseButtons != MouseButtons.None)
            inside = true;

        if (PageReady && !HitRectsReceived && (_tickCount - _pageLoadTick) > 125)
            _inputFailSafe = true;

        SetClickThrough(!inside && !_inputFailSafe);
    }

    public bool ApplyHitRectsJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            double vw = root.TryGetProperty("width", out var wEl) ? wEl.GetDouble() : 0;
            double vh = root.TryGetProperty("height", out var hEl) ? hEl.GetDouble() : 0;
            if (vw <= 0 || vh <= 0) return false;

            var list = new List<Rectangle>();
            if (root.TryGetProperty("rects", out var rArr) && rArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in rArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 4) continue;
                    double l = item[0].GetDouble();
                    double t = item[1].GetDouble();
                    double r = item[2].GetDouble();
                    double b = item[3].GetDouble();
                    if (r <= l || b <= t) continue;
                    list.Add(new Rectangle(
                        (int)Math.Floor(l) - HitPadding,
                        (int)Math.Floor(t) - HitPadding,
                        (int)Math.Ceiling(r - l) + HitPadding * 2,
                        (int)Math.Ceiling(b - t) + HitPadding * 2));
                }
            }

            _hitViewport = (vw, vh);
            _hitRects = list;
            HitRectsReceived = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void SetClickThrough(bool enable)
    {
        if (_clickThrough == enable || !IsHandleCreated) return;
        try
        {
            int style = ControlEngine.GetWindowLongW(Handle, GWL_EXSTYLE);
            int next = enable
                ? (style | WS_EX_LAYERED | WS_EX_TRANSPARENT)
                : ((style | WS_EX_LAYERED) & ~WS_EX_TRANSPARENT);
            SetWindowLongW(Handle, GWL_EXSTYLE, next);
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020);
            _clickThrough = enable;
        }
        catch { }
    }

    public void QuitApplication()
    {
        _tickTimer.Stop();
        _metricsTimer.Stop();
        try { if (IsHandleCreated) UnregisterHotKey(Handle, HOTKEY_ID); } catch { }
        Agent.Abort();
        Application.Exit();
    }
}

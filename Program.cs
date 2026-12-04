using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text.Json;
using System.Windows.Forms;

namespace EchoApp;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool smokeMode = args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase));

        using var mutex = new Mutex(true, smokeMode ? @"Local\EchoDesktopSmokeMutex" : @"Local\EchoDesktopCompanionMutex", out bool createdNew);
        if (!createdNew && !smokeMode)
            return 0;

        InstallCrashLogger();
        ApplicationConfiguration.Initialize();

        using var form = new OverlayForm();
        using var tray = smokeMode ? null : CreateTrayIcon(form);
        form.TrayIcon = tray;

        if (smokeMode)
            RunSmokeHarness(form);

        Application.Run(form);
        if (tray is not null) tray.Visible = false;
        return SmokeExitCode;
    }

    public static int SmokeExitCode { get; private set; }

    private static NotifyIcon CreateTrayIcon(OverlayForm form)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Sohbeti Aç (Ctrl+Shift+Space)", null, (_, _) => form.SummonChat());
        menu.Items.Add("Gizle / Göster", null, (_, _) => form.Visible = !form.Visible);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Çıkış", null, (_, _) => form.QuitApplication());

        var icon = BuildEchoTrayIcon();
        var tray = new NotifyIcon
        {
            Icon = icon,
            Text = "Echo AI (Ctrl+Shift+Space)",
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.DoubleClick += (_, _) => form.SummonChat();
        return tray;
    }

    private static Icon BuildEchoTrayIcon()
    {
        using var bmp = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bodyBrush = new SolidBrush(Color.FromArgb(56, 189, 248));
            g.FillEllipse(bodyBrush, 6, 6, 52, 52);
            using var eyeBrush = new SolidBrush(Color.White);
            g.FillEllipse(eyeBrush, 20, 23, 8, 15);
            g.FillEllipse(eyeBrush, 36, 23, 8, 15);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    private static void InstallCrashLogger()
    {
        Application.ThreadException += (_, e) => LogCrash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) LogCrash(ex);
        };
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(EchoPaths.DataDir);
            File.AppendAllText(EchoPaths.CrashFile, $"[{DateTime.Now:O}] {ex}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>
    /// End-to-end Windows GUI + WebView2 + click-through smoke test (--smoke-test).
    /// </summary>
    private static async void RunSmokeHarness(OverlayForm form)
    {
        try
        {
            await WaitUntilAsync(() => form.PageReady && form.HitRectsReceived, "WebView2 page & hit-rects", 20000);
            await WaitUntilAsync(async () =>
            {
                string r = await form.WebView.CoreWebView2.ExecuteScriptAsync(
                    "document.getElementById('chatPanel').classList.contains('open')");
                return r == "true";
            }, "chatPanel auto-open", 10000);

            // Çok sayıda mesaj eklendiğinde mesaj kutularının ezilmediğini (flex-shrink: 0) doğrula!
            string heightOk = await form.WebView.CoreWebView2.ExecuteScriptAsync(@"
                (() => {
                    const box = document.getElementById('chatMsgs');
                    for (let i = 0; i < 25; i++) {
                        const d = document.createElement('div');
                        d.className = 'msg msg-echo';
                        d.textContent = 'Uzun test mesajı satırı numara ' + i;
                        box.appendChild(d);
                    }
                    const first = box.querySelector('.msg');
                    return first && first.getBoundingClientRect().height >= 26 && box.scrollHeight > box.clientHeight;
                })()");
            if (heightOk != "true")
                throw new InvalidOperationException($"Mesaj kutusu ezilme testi başarısız: {heightOk}");

            // Boş alana imleç götürünce click-through AÇIK olmalı
            ControlEngine.Move(30, 30);
            await WaitUntilAsync(() => form.IsClickThrough, "empty desktop area click-through", 5000);

            // Ayar butonunun üstüne imleç götürünce click-through KAPALI olmalı ve gerçek tıklama çalışmalı
            string rectRaw = await form.WebView.CoreWebView2.ExecuteScriptAsync(@"
                (() => {
                    const r = document.getElementById('btnCfg').getBoundingClientRect();
                    const w = window.innerWidth, h = window.innerHeight;
                    return JSON.stringify({ x: r.left + r.width / 2, y: r.top + r.height / 2, w, h });
                })()");
            string? rectJson = JsonSerializer.Deserialize<string>(rectRaw);
            using var doc = JsonDocument.Parse(rectJson!);
            double cx = doc.RootElement.GetProperty("x").GetDouble();
            double cy = doc.RootElement.GetProperty("y").GetDouble();
            double vw = doc.RootElement.GetProperty("w").GetDouble();
            double vh = doc.RootElement.GetProperty("h").GetDouble();

            var origin = form.WebView.PointToScreen(Point.Empty);
            int sx = origin.X + (int)Math.Round(cx * form.WebView.Width / vw);
            int sy = origin.Y + (int)Math.Round(cy * form.WebView.Height / vh);

            ControlEngine.Move(sx, sy);
            await WaitUntilAsync(() => !form.IsClickThrough, "button area interactive", 5000);
            ControlEngine.Click(sx, sy);

            await WaitUntilAsync(async () =>
            {
                string r = await form.WebView.CoreWebView2.ExecuteScriptAsync(
                    "document.getElementById('cfgBox').classList.contains('open')");
                return r == "true";
            }, "physical SendInput click opens cfgBox", 5000);

            Console.WriteLine("SMOKE_PASS: WebView2 overlay, anti-squish scroll, click-through, and SendInput verified.");
            SmokeExitCode = 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SMOKE_FAIL: {ex}");
            SmokeExitCode = 1;
        }
        finally
        {
            form.QuitApplication();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> cond, string desc, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (cond()) return;
            await Task.Delay(35);
        }
        throw new TimeoutException($"Timed out waiting for {desc}");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> cond, string desc, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (await cond()) return;
            await Task.Delay(45);
        }
        throw new TimeoutException($"Timed out waiting for {desc}");
    }
}

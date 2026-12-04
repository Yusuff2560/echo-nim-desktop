using System.Drawing;
using System.Drawing.Imaging;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace EchoApp;

public sealed record QuickMetrics(int CpuPercent, int RamPercent, double RamUsedGb, double RamTotalGb, double DiskFreeGb);

/// <summary>
/// Ekstra sistem modülleri: canlı CPU/RAM/Disk telemetrisi, pano (clipboard), ekran görüntüsü kaydetme ve hızlı dosya arama.
/// </summary>
public static class SystemModule
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    private static ulong _prevIdle;
    private static ulong _prevTotal;
    private static int _lastCpu;
    private static readonly object CpuLock = new();

    public static int SampleCpuPercent()
    {
        lock (CpuLock)
        {
            if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
                return _lastCpu;

            ulong idle = idleFt.ToUInt64();
            ulong total = kernelFt.ToUInt64() + userFt.ToUInt64();
            if (_prevTotal != 0 && total > _prevTotal)
            {
                ulong diffIdle = idle - _prevIdle;
                ulong diffTotal = total - _prevTotal;
                int busy = (int)Math.Round((1.0 - (double)diffIdle / diffTotal) * 100.0);
                _lastCpu = Math.Clamp(busy, 0, 100);
            }
            _prevIdle = idle;
            _prevTotal = total;
            return _lastCpu;
        }
    }

    public static QuickMetrics GetQuickMetrics()
    {
        int cpu = SampleCpuPercent();
        var mem = new MEMORYSTATUSEX();
        double totalGb = 0, usedGb = 0;
        int ramPct = 0;
        if (GlobalMemoryStatusEx(mem))
        {
            ramPct = (int)mem.dwMemoryLoad;
            totalGb = Math.Round(mem.ullTotalPhys / (1024.0 * 1024 * 1024), 1);
            double availGb = mem.ullAvailPhys / (1024.0 * 1024 * 1024);
            usedGb = Math.Round(Math.Max(0, totalGb - availGb), 1);
        }

        double freeC = 0;
        try
        {
            var cDrive = DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady && d.Name.StartsWith("C", StringComparison.OrdinalIgnoreCase))
                         ?? DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady);
            if (cDrive is not null)
                freeC = Math.Round(cDrive.AvailableFreeSpace / (1024.0 * 1024 * 1024), 1);
        }
        catch { }

        return new QuickMetrics(cpu, ramPct, usedGb, totalGb, freeC);
    }

    public static string GetDetailedSystemReport()
    {
        var m = GetQuickMetrics();
        var drives = new List<string>();
        foreach (var d in DriveInfo.GetDrives().Where(x => x.IsReady))
        {
            double free = Math.Round(d.AvailableFreeSpace / (1024.0 * 1024 * 1024), 1);
            double total = Math.Round(d.TotalSize / (1024.0 * 1024 * 1024), 1);
            drives.Add($"{d.Name.TrimEnd('\\')} {free}/{total} GB boş");
        }

        string ip = "yok";
        try
        {
            ip = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "yok";
        }
        catch { }

        var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        string power = SystemInformation.PowerStatus.BatteryChargeStatus == BatteryChargeStatus.NoSystemBattery
            ? "Masaüstü (AC)"
            : $"%{Math.Round(SystemInformation.PowerStatus.BatteryLifePercent * 100)}";

        return $"CPU: %{m.CpuPercent} | RAM: {m.RamUsedGb}/{m.RamTotalGb} GB (%{m.RamPercent}) | Diskler: {string.Join(", ", drives)} | IP: {ip} | Güç: {power} | Açık kalma: {(int)up.TotalHours}sa {up.Minutes}dk";
    }

    public static void SetClipboard(string text)
    {
        var thread = new Thread(() =>
        {
            try { Clipboard.SetText(text ?? ""); } catch { }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(1200);
    }

    public static string GetClipboard()
    {
        string result = "";
        var thread = new Thread(() =>
        {
            try { if (Clipboard.ContainsText()) result = Clipboard.GetText(); } catch { }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(1200);
        return result;
    }

    public static string SaveCleanScreenshot()
    {
        string pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        string dir = Path.Combine(pics, "Echo");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"Echo_{DateTime.Now:yyyyMMdd_HHmmss}.png");

        var bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        using var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    public static List<string> SearchUserFiles(string query, int maxResults = 10)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(query)) return found;
        string q = query.Trim();

        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        ];

        foreach (string root in roots.Where(Directory.Exists))
        {
            try
            {
                var opts = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 2,
                    MatchCasing = MatchCasing.CaseInsensitive
                };
                foreach (string f in Directory.EnumerateFileSystemEntries(root, $"*{q}*", opts))
                {
                    found.Add(f);
                    if (found.Count >= maxResults) return found;
                }
            }
            catch { }
        }
        return found;
    }
}

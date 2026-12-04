using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EchoApp;

public sealed class EchoSettings
{
    [JsonPropertyName("apiKey")]
    public string ApiKey { get; set; } = "";

    [JsonPropertyName("model")]
    public string Model { get; set; } = EchoPaths.DefaultModel;
}

public static class EchoPaths
{
    public const string NimUrl = "https://integrate.api.nvidia.com/v1/chat/completions";
    public const string DefaultModel = "nvidia/nemotron-3.5-super-vl-120b-a12b";

    public static string DataDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Echo");

    public static string LegacyDir { get; set; } = @"C:\Echo";

    public static string ConfigFile => Path.Combine(DataDir, "config.json");
    public static string LogFile => Path.Combine(DataDir, "log.txt");
    public static string CrashFile => Path.Combine(DataDir, "crash.log");
    public static string LegacyConfigFile => Path.Combine(LegacyDir, "config.json");
    public static string LegacyLogFile => Path.Combine(LegacyDir, "log.txt");

    public static bool IsNewPc() => !File.Exists(LogFile) && !File.Exists(LegacyLogFile);

    public static void AppendLog(string line)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.AppendAllText(LogFile, $"[{DateTime.Now:HH:mm:ss}] {line.Trim()}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
    }

    public static EchoSettings LoadSettings()
    {
        var result = new EchoSettings();
        string path = File.Exists(ConfigFile) ? ConfigFile : LegacyConfigFile;
        if (File.Exists(path))
        {
            try
            {
                string raw = File.ReadAllText(path, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<EchoSettings>(raw);
                if (loaded is not null)
                {
                    if (!string.IsNullOrWhiteSpace(loaded.ApiKey)) result.ApiKey = loaded.ApiKey.Trim();
                    if (!string.IsNullOrWhiteSpace(loaded.Model)) result.Model = loaded.Model.Trim();
                }
            }
            catch { }
        }

        string? envKey = Environment.GetEnvironmentVariable("NVIDIA_API_KEY")?.Trim();
        if (!string.IsNullOrEmpty(envKey))
            result.ApiKey = envKey;

        if (string.IsNullOrWhiteSpace(result.Model))
            result.Model = DefaultModel;

        return result;
    }

    public static void SaveSettings(string apiKey, string model)
    {
        Directory.CreateDirectory(DataDir);
        var payload = new EchoSettings
        {
            ApiKey = (apiKey ?? "").Trim(),
            Model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim()
        };
        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(ConfigFile, json, Encoding.UTF8);
    }
}

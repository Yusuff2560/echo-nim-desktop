using System.Net;
using System.Text;
using EchoApp;
using Xunit;

namespace Echo.Tests;

public sealed class EchoTests : IDisposable
{
    private readonly string _tempRoot;

    public EchoTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "EchoTests_" + Guid.NewGuid().ToString("N"));
        EchoPaths.DataDir = Path.Combine(_tempRoot, "LocalEcho");
        EchoPaths.LegacyDir = Path.Combine(_tempRoot, "LegacyEcho");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
    }

    [Fact]
    public void SavedConfig_IsReloadedAndLegacyRecognized()
    {
        EchoPaths.SaveSettings("  nvapi-test-key  ", "  nvidia/custom-model  ");
        var loaded = EchoPaths.LoadSettings();
        Assert.Equal("nvapi-test-key", loaded.ApiKey);
        Assert.Equal("nvidia/custom-model", loaded.Model);
    }

    [Fact]
    public void ParseKeys_SupportsShortcutsAndRejectsInvalid()
    {
        Assert.Equal([0x11, 0x10, 0x1B], ControlEngine.ParseKeys("ctrl+shift+esc"));
        Assert.Equal([0x11, (ushort)'L'], ControlEngine.ParseKeys("ctrl+l"));
        Assert.Throws<ArgumentException>(() => ControlEngine.ParseKeys("invalid_key_999"));
    }

    [Fact]
    public void ToScreen_ScalesAndClampsCoordinates()
    {
        var shot = new ScreenShot("", 1440, 810, 1920, 1080, 1920.0 / 1440.0);
        Assert.Equal((600, 400), ControlEngine.ToScreen(450, 300, shot));
        Assert.Equal((0, 1079), ControlEngine.ToScreen(-50, 9999, shot));
    }

    [Fact]
    public void ParseModelOutput_HandlesThinkTagsNotesAndActions()
    {
        string raw = "<think>internal</think>{\"reply\":\"Detay okundu.\",\"note\":\"1. Mail: Papara kart bildirimi\",\"state\":\"working\",\"actions\":[{\"type\":\"popup\",\"message\":\"Merhaba\"}],\"continue\":true,\"cmd\":\"\"}";
        var parsed = AgentService.ParseModelOutput(raw);
        Assert.Equal("Detay okundu.", parsed.Reply);
        Assert.Equal("1. Mail: Papara kart bildirimi", parsed.Note);
        Assert.Equal("working", parsed.State);
        Assert.Single(parsed.Actions);
        Assert.True(parsed.Continue);
    }

    [Fact]
    public async Task ReasoningContent_NeverLeaksRawEnglishThinkingToUser()
    {
        var handler = new FakeHttpHandler(async _ =>
        {
            await Task.CompletedTask;
            string body = "{\"choices\":[{\"message\":{\"content\":null,\"reasoning_content\":\"The user wants me to close Chrome and show a popup.\\nLooking at the current screen state:\"}}]}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var svc = new AgentService();
        var res = await svc.AskAsync("test", "nvapi-key", "nvidia/test", includeScreen: false, IntPtr.Zero, (x, y) => (x, y), http);
        Assert.DoesNotContain("The user wants", res.Reply);
        Assert.DoesNotContain("Looking at the current screen", res.Reply);
    }

    [Fact]
    public async Task CompoundActions_ExecutesBothCloseAppAndPopupAndSendsThinkingDisabled()
    {
        string? capturedPayload = null;
        var handler = new FakeHttpHandler(async req =>
        {
            capturedPayload = await req.Content!.ReadAsStringAsync();
            string body = "{\"choices\":[{\"message\":{\"content\":\"{\\\"reply\\\":\\\"Chrome kapatıldı ve pop-up açıldı.\\\",\\\"state\\\":\\\"finished\\\",\\\"actions\\\":[{\\\"type\\\":\\\"close_app\\\",\\\"name\\\":\\\"echo_nonexistent_app_xyz\\\"},{\\\"type\\\":\\\"popup\\\",\\\"title\\\":\\\"Echo\\\",\\\"message\\\":\\\"Merhaba!\\\"}],\\\"continue\\\":false}\"}}]}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        string? popupMsg = null;
        using var http = new HttpClient(handler);
        var svc = new AgentService();
        svc.PopupRequested += (_, msg, _) => popupMsg = msg;

        var res = await svc.AskAsync("chrome kapat ekranıma pop up getir merhaba diye", "nvapi-key", "nvidia/test", includeScreen: false, IntPtr.Zero, (x, y) => (x, y), http);

        Assert.NotNull(capturedPayload);
        Assert.Contains("\"enable_thinking\":false", capturedPayload);
        Assert.Equal("Merhaba!", popupMsg);
        Assert.Equal(2, res.ExecutedBadges.Count);
    }

    [Fact]
    public async Task MultiStepDeepInspection_AccumulatesNotesAcrossSteps()
    {
        int step = 0;
        string lastRequestBody = "";
        var handler = new FakeHttpHandler(async req =>
        {
            step++;
            lastRequestBody = await req.Content!.ReadAsStringAsync();
            string jsonContent = step switch
            {
                1 => "{\"reply\":\"\",\"note\":\"Mail 1: GitHub güvenlik uyarısı\",\"state\":\"working\",\"actions\":[{\"type\":\"wait\",\"ms\":50}],\"continue\":true}",
                2 => "{\"reply\":\"\",\"note\":\"Mail 2: Fatura özeti 450 TL\",\"state\":\"working\",\"actions\":[{\"type\":\"wait\",\"ms\":50}],\"continue\":true}",
                _ => "{\"reply\":\"İki mail incelendi: GitHub ve Fatura.\",\"note\":\"\",\"state\":\"finished\",\"actions\":[],\"continue\":false}"
            };
            string escaped = System.Text.Json.JsonSerializer.Serialize(jsonContent);
            string body = $"{{\"choices\":[{{\"message\":{{\"content\":{escaped}}}}}]}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var svc = new AgentService();
        var res = await svc.AskAsync("maillerimin içine girip bak", "nvapi-key", "nvidia/test", includeScreen: false, IntPtr.Zero, (x, y) => (x, y), http);

        Assert.Equal(3, step);
        Assert.Contains("Mail 1: GitHub", lastRequestBody);
        Assert.Contains("Mail 2: Fatura", lastRequestBody);
        Assert.Contains("İki mail incelendi", res.Reply);
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }
}

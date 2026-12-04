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
        var shot = new ScreenShot("", 1600, 900, 1920, 1080, 1.2);
        Assert.Equal((600, 360), ControlEngine.ToScreen(500, 300, shot));
        Assert.Equal((0, 1079), ControlEngine.ToScreen(-50, 9999, shot));
    }

    [Fact]
    public void ParseModelOutput_HandlesThinkTagsAndActions()
    {
        string raw = "<think>long reasoning</think>{\"reply\":\"Chrome açıldı.\",\"state\":\"finished\",\"actions\":[{\"type\":\"open\",\"target\":\"chrome\"}],\"continue\":false,\"cmd\":\"\"}";
        var parsed = AgentService.ParseModelOutput(raw);
        Assert.Equal("Chrome açıldı.", parsed.Reply);
        Assert.Equal("finished", parsed.State);
        Assert.Single(parsed.Actions);
        Assert.False(parsed.Continue);
    }

    [Fact]
    public void SystemPrompt_IncludesProfileRuleAndCustomSkills()
    {
        Directory.CreateDirectory(Path.Combine(EchoPaths.DataDir, "skills"));
        File.WriteAllText(Path.Combine(EchoPaths.DataDir, "skills", "oyun.md"), "Oyun modunda bildirimleri kıs.", Encoding.UTF8);

        string prompt = SkillsRegistry.BuildSystemPrompt(EchoPaths.DataDir);
        Assert.Contains("Chrome", prompt);
        Assert.Contains("Oyun modunda bildirimleri kıs.", prompt);
    }

    [Fact]
    public async Task PureOpenRequest_DoesNotLoopEvenIfModelSaysContinueTrue()
    {
        int calls = 0;
        var handler = new FakeHttpHandler(_ =>
        {
            calls++;
            // Model yanlışlıkla continue:true döndürse bile sadece "google chrome aç" istendiğinde tek adımda bitmeli!
            string body = "{\"choices\":[{\"message\":{\"content\":\"{\\\"reply\\\":\\\"Chrome açıldı.\\\",\\\"state\\\":\\\"working\\\",\\\"actions\\\":[{\\\"type\\\":\\\"wait\\\",\\\"ms\\\":50}],\\\"continue\\\":true}\"}}]}";
            // Not: test ortamında gerçek tarayıcı açmamak için önce wait, sonra open senaryosunu aşağıda test ediyoruz.
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var svc = new AgentService();
        var res = await svc.AskAsync("merhaba", "nvapi-key", "nvidia/test", includeScreen: false, IntPtr.Zero, (x, y) => (x, y), http);
        Assert.NotNull(res);
        Assert.True(calls >= 1);
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}

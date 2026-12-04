using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EchoApp;

public sealed record ParsedModelReply(
    string Reply,
    string Note,
    string State,
    string Shape,
    string Cmd,
    List<JsonElement> Actions,
    bool Continue,
    List<string> ExecutedBadges);

public sealed class AgentService
{
    public const int MaxAgentSteps = 24;
    public const int MaxTokens = 2400;

    private static readonly HashSet<string> ValidStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "idle", "greeting", "curious", "thinking", "working",
        "alerting", "finished", "blocked", "drowsy"
    };

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(8),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        AutomaticDecompression = DecompressionMethods.All,
        EnableMultipleHttp2Connections = true
    })
    {
        Timeout = TimeSpan.FromSeconds(45),
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };

    private readonly List<(string Role, string Text)> _history = new();
    private readonly object _sync = new();
    private CancellationTokenSource? _activeCts;
    private bool _cmdBusy;

    public event Action<string>? StepChanged;
    public event Action<bool, int, int, bool, string>? CursorChanged;
    public event Action<bool>? AuraChanged;
    public event Action<string, string, int>? PopupRequested;
    public event Action<string, string>? NotifyRequested;
    public event Action<string>? SelfControlRequested;
    public Func<ScreenShot>? CustomScreenCapturer { get; set; }

    public static void PreWarmConnection()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var req = new HttpRequestMessage(HttpMethod.Head, "https://integrate.api.nvidia.com");
                using var _ = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            }
            catch { }
        });
    }

    public bool IsBusy
    {
        get { lock (_sync) return _activeCts is not null; }
    }

    public void ClearHistory()
    {
        lock (_sync) _history.Clear();
    }

    public void Abort()
    {
        lock (_sync)
        {
            try { _activeCts?.Cancel(); } catch { }
        }
    }

    public static ParsedModelReply ParseModelOutput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new ParsedModelReply("Model boş yanıt döndürdü.", "", "blocked", "", "", [], false, []);

        string text = Regex.Replace(raw, @"<think>.*?</think>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        int closeIdx = text.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (closeIdx >= 0)
            text = text[(closeIdx + "</think>".Length)..];
        else
        {
            int openIdx = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
            if (openIdx >= 0) text = text[..openIdx];
        }
        text = text.Trim();

        JsonElement? foundObj = FindJsonWithReply(text);
        if (foundObj is null)
        {
            var m = Regex.Match(text, @"""reply""\s*:\s*""((?:[^""\\]|\\.)*)", RegexOptions.Singleline);
            if (m.Success)
            {
                string salvaged = Regex.Unescape(m.Groups[1].Value);
                return new ParsedModelReply(salvaged, "", "idle", "", "", [], false, []);
            }

            string plain = Regex.Replace(text, @"```(?:json)?", "", RegexOptions.IgnoreCase).Trim('`', ' ', '\n', '\r', '\t');
            if (string.IsNullOrEmpty(plain) || LooksLikeInternalThinking(plain))
                return new ParsedModelReply("Yanıt hazırlanırken biçim hatası oluştu; lütfen tekrar dene.", "", "blocked", "", "", [], false, []);
            if (plain.Length > 900) plain = plain[..900];
            return new ParsedModelReply(plain, "", "idle", "", "", [], false, []);
        }

        var obj = foundObj.Value;
        string reply = obj.TryGetProperty("reply", out var rProp) && rProp.ValueKind == JsonValueKind.String
            ? (rProp.GetString() ?? "").Trim()
            : "";
        string note = obj.TryGetProperty("note", out var nProp) && nProp.ValueKind == JsonValueKind.String
            ? (nProp.GetString() ?? "").Trim()
            : "";
        string state = obj.TryGetProperty("state", out var sProp) && sProp.ValueKind == JsonValueKind.String
            ? (sProp.GetString() ?? "idle").Trim().ToLowerInvariant()
            : "idle";
        if (!ValidStates.Contains(state)) state = "idle";

        string shape = obj.TryGetProperty("shape", out var shProp) && shProp.ValueKind == JsonValueKind.String
            ? (shProp.GetString() ?? "").Trim().ToLowerInvariant()
            : "";
        string cmd = obj.TryGetProperty("cmd", out var cProp) && cProp.ValueKind == JsonValueKind.String
            ? (cProp.GetString() ?? "").Trim()
            : "";
        bool cont = obj.TryGetProperty("continue", out var contProp) && contProp.ValueKind == JsonValueKind.True;

        var actions = new List<JsonElement>();
        if (obj.TryGetProperty("actions", out var actProp) && actProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in actProp.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.Object)
                    actions.Add(el.Clone());
            }
        }

        return new ParsedModelReply(reply, note, state, shape, cmd, actions, cont, []);
    }

    private static JsonElement? FindJsonWithReply(string text)
    {
        int idx = text.IndexOf('{');
        while (idx >= 0)
        {
            int depth = 0;
            bool inStr = false;
            bool esc = false;
            for (int i = idx; i < text.Length; i++)
            {
                char ch = text[i];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (ch == '\\') esc = true;
                    else if (ch == '"') inStr = false;
                    continue;
                }
                if (ch == '"') inStr = true;
                else if (ch == '{') depth++;
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        string candidate = text.Substring(idx, i - idx + 1);
                        try
                        {
                            using var doc = JsonDocument.Parse(candidate);
                            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                                (doc.RootElement.TryGetProperty("reply", out _) ||
                                 doc.RootElement.TryGetProperty("actions", out _) ||
                                 doc.RootElement.TryGetProperty("note", out _)))
                            {
                                return doc.RootElement.Clone();
                            }
                        }
                        catch { }
                        break;
                    }
                }
            }
            idx = text.IndexOf('{', idx + 1);
        }
        return null;
    }

    private static bool LooksLikeInternalThinking(string text)
    {
        return Regex.IsMatch(text,
            @"^(The user wants|Looking at the current screen|Let's analyze|We need to|First, let's|I should check|User asked)",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
    }

    private static bool IsPureSimpleOpenRequest(string userText)
    {
        string t = userText.Trim().ToLowerInvariant();
        if (Regex.IsMatch(t, @"\b(ve|sonra|gir|yaz|ara|tıkla|seç|oynat|indir|kapat|bak|incele|oku|pop|getir)\b"))
            return false;
        return Regex.IsMatch(t, @"^[a-z0-9ğüşıöç\s\.\-]+?\s+(aç|başlat|çalıştır)[.!?]*$");
    }

    public async Task<ParsedModelReply> AskAsync(
        string userText,
        string apiKey,
        string model,
        bool includeScreen,
        IntPtr echoHwnd,
        Func<int, int, (int CssX, int CssY)> coordMapper,
        HttpClient? customHttp = null)
    {
        CancellationTokenSource cts;
        lock (_sync)
        {
            if (_activeCts is not null)
                return new ParsedModelReply("Önceki işlemi hâlâ yürütüyorum; bitmesini bekle veya Durdur'a bas.", "", "thinking", "", "", [], false, []);
            _activeCts = new CancellationTokenSource();
            cts = _activeCts;
        }

        var token = cts.Token;
        var allBadges = new List<string>();

        try
        {
            var saved = EchoPaths.LoadSettings();
            string resolvedKey = !string.IsNullOrWhiteSpace(apiKey) ? apiKey.Trim() : saved.ApiKey;
            string resolvedModel = !string.IsNullOrWhiteSpace(model) ? model.Trim() : saved.Model;

            if (string.IsNullOrWhiteSpace(resolvedKey))
                return new ParsedModelReply("NVIDIA NIM API anahtarı girilmemiş. Üstteki Ayar butonundan nvapi-... anahtarını kaydet.", "", "alerting", "", "", [], false, []);

            List<(string Role, string Text)> snapshot;
            lock (_sync)
            {
                _history.Add(("user", userText));
                while (_history.Count > 12) _history.RemoveAt(0);
                snapshot = new List<(string Role, string Text)>(_history);
            }
            EchoPaths.AppendLog($"Kullanıcı: {userText}");

            var loopNotes = new List<string>();
            var collectedNotes = new List<string>();
            string carriedCmd = "";
            ulong? prevVisualHash = null;
            bool lastStepHadClick = false;
            ParsedModelReply? finalReply = null;
            bool pureOpen = IsPureSimpleOpenRequest(userText);

            for (int step = 0; step < MaxAgentSteps; step++)
            {
                if (token.IsCancellationRequested || ControlEngine.EscapePressed())
                {
                    finalReply = new ParsedModelReply(
                        BuildInterruptedReply("İşlem durduruldu.", collectedNotes), "", "idle", "", "", [], false, allBadges);
                    break;
                }

                StepChanged?.Invoke(step == 0
                    ? (includeScreen ? "Ekran okunuyor..." : "Düşünüyor...")
                    : $"Derin inceleme / kontrol (Adım {step + 1}/{MaxAgentSteps})...");

                var (parsed, shot) = await CallNimOnceAsync(
                    resolvedKey, resolvedModel, snapshot, includeScreen, echoHwnd,
                    loopNotes, collectedNotes, prevVisualHash, lastStepHadClick,
                    CustomScreenCapturer, customHttp ?? SharedHttp, token);

                if (shot is not null)
                    prevVisualHash = shot.VisualHash;

                if (!string.IsNullOrWhiteSpace(parsed.Note))
                {
                    collectedNotes.Add($"[{collectedNotes.Count + 1}] {parsed.Note}");
                    EchoPaths.AppendLog($"Not ({collectedNotes.Count}): {parsed.Note}");
                }

                if (!string.IsNullOrWhiteSpace(parsed.Cmd))
                    carriedCmd = parsed.Cmd;

                if (parsed.Actions.Count == 0)
                {
                    string replyText = !string.IsNullOrWhiteSpace(parsed.Reply)
                        ? parsed.Reply
                        : (collectedNotes.Count > 0 ? string.Join("\n", collectedNotes) : "Tamamlandı.");
                    finalReply = parsed with
                    {
                        Reply = replyText,
                        Cmd = !string.IsNullOrWhiteSpace(parsed.Cmd) ? parsed.Cmd : carriedCmd,
                        ExecutedBadges = allBadges
                    };
                    break;
                }

                AuraChanged?.Invoke(true);
                lastStepHadClick = parsed.Actions.Any(a => string.Equals(GetStr(a, "type"), "click", StringComparison.OrdinalIgnoreCase));
                var stepResults = await ExecuteActionsAsync(parsed.Actions, shot, echoHwnd, coordMapper, allBadges, token);
                EchoPaths.AppendLog($"Adım {step + 1}: {string.Join("; ", stepResults)}");

                if (token.IsCancellationRequested || ControlEngine.EscapePressed())
                {
                    finalReply = new ParsedModelReply(
                        BuildInterruptedReply("Kontrol durduruldu.", collectedNotes), "", "idle", "", "", [], false, allBadges);
                    break;
                }

                bool onlyOpenAction = parsed.Actions.Count == 1 &&
                                      parsed.Actions[0].TryGetProperty("type", out var tp) &&
                                      string.Equals(tp.GetString(), "open", StringComparison.OrdinalIgnoreCase);

                if (parsed.Continue && !(pureOpen && onlyOpenAction) && step < MaxAgentSteps - 1)
                {
                    StepChanged?.Invoke($"Adım {step + 1} tamamlandı ✓ — sıradaki detay okunuyor...");
                    loopNotes.Add($"Adım {step + 1} uygulandı: {string.Join("; ", stepResults)}.");
                    // Yürütme geçmişini şişirmemek için son 8 adım kaydını tut (notlar ayrı listede tam tutulur)
                    if (loopNotes.Count > 8) loopNotes.RemoveAt(0);
                    await Task.Delay(240, token);
                    continue;
                }

                string finalMsg = string.IsNullOrWhiteSpace(parsed.Reply)
                    ? (collectedNotes.Count > 0 ? string.Join("\n", collectedNotes) : "Tamamlandı.")
                    : parsed.Reply;
                string finalState = parsed.State is "idle" or "working" ? "finished" : parsed.State;
                string finalCmd = !string.IsNullOrWhiteSpace(parsed.Cmd) ? parsed.Cmd : carriedCmd;
                finalReply = new ParsedModelReply(finalMsg, "", finalState, parsed.Shape, finalCmd, [], false, allBadges);
                break;
            }

            finalReply ??= new ParsedModelReply(
                BuildInterruptedReply("Adım sınırına ulaşıldı; şu ana kadar toplanan bulgular:", collectedNotes),
                "", "finished", "", carriedCmd, [], false, allBadges);

            string assistantJson = JsonSerializer.Serialize(new
            {
                reply = finalReply.Reply,
                note = "",
                state = finalReply.State,
                shape = finalReply.Shape,
                actions = Array.Empty<object>(),
                @continue = false,
                cmd = finalReply.Cmd
            });
            lock (_sync)
            {
                _history.Add(("assistant", assistantJson));
                while (_history.Count > 12) _history.RemoveAt(0);
            }
            EchoPaths.AppendLog($"Echo: {Shorten(finalReply.Reply, 200)}");
            return finalReply;
        }
        catch (OperationCanceledException)
        {
            if (token.IsCancellationRequested)
                return new ParsedModelReply("İşlem iptal edildi.", "", "idle", "", "", [], false, allBadges);
            EchoPaths.AppendLog("NIM zaman aşımı.");
            return new ParsedModelReply("NIM yanıtı zaman aşımına uğradı (45 sn). Tekrar deneyebilirsin.", "", "blocked", "", "", [], false, allBadges);
        }
        catch (Exception ex)
        {
            EchoPaths.AppendLog($"NIM hata: {ex.Message}");
            string msg = ex.Message.Length > 130 ? ex.Message[..130] : ex.Message;
            return new ParsedModelReply($"Bağlantı hatası: {msg}", "", "blocked", "", "", [], false, allBadges);
        }
        finally
        {
            CursorChanged?.Invoke(false, 0, 0, false, "");
            AuraChanged?.Invoke(false);
            lock (_sync)
            {
                _activeCts?.Dispose();
                _activeCts = null;
            }
        }
    }

    private static string BuildInterruptedReply(string header, List<string> notes) =>
        notes.Count == 0 ? header : $"{header}\n\n" + string.Join("\n", notes);

    private static async Task<(ParsedModelReply Parsed, ScreenShot? Shot)> CallNimOnceAsync(
        string apiKey,
        string model,
        List<(string Role, string Text)> history,
        bool includeScreen,
        IntPtr echoHwnd,
        List<string> loopNotes,
        List<string> collectedNotes,
        ulong? prevVisualHash,
        bool lastStepHadClick,
        Func<ScreenShot>? customCapturer,
        HttpClient http,
        CancellationToken token)
    {
        ScreenShot? shot = null;
        string sysPrompt = SkillsRegistry.BuildSystemPrompt(EchoPaths.DataDir);
        var messages = new List<object>
        {
            new { role = "system", content = sysPrompt }
        };

        for (int i = 0; i < history.Count; i++)
        {
            bool isLastUser = i == history.Count - 1 && history[i].Role == "user";
            if (isLastUser && includeScreen)
            {
                try
                {
                    shot = customCapturer is not null
                        ? customCapturer()
                        : ControlEngine.CaptureScreen(maxWidth: 1440, drawGrid: true, jpegQuality: 76);
                    var sb = new StringBuilder(1024);
                    sb.Append(history[i].Text).Append("\n\n").Append(BuildScreenContext(shot, echoHwnd));

                    if (collectedNotes.Count > 0)
                        sb.Append("\n\n[ŞU ANA KADAR TOPLANAN DETAY NOTLARI (HAFIZA)]\n").Append(string.Join("\n", collectedNotes));

                    if (loopNotes.Count > 0)
                    {
                        sb.Append("\n\n[SON ADIMLAR]\n").Append(string.Join("\n", loopNotes));
                        if (lastStepHadClick && prevVisualHash.HasValue)
                        {
                            int diffBits = BitOperations.PopCount(prevVisualHash.Value ^ shot.VisualHash);
                            if (diffBits <= 1)
                            {
                                sb.Append("\n[UYARI: Son tıklamadan sonra ekran görüntüsü Neredeyse HİÇ DEĞİŞMEDİ! Aynı (x,y) noktasına tekrar tıklama; öğenin metin kısmına tıkla, çift tıkla veya klavye kullan.]");
                            }
                        }
                    }

                    messages.Add(new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = sb.ToString() },
                            new { type = "image_url", image_url = new { url = $"data:image/jpeg;base64,{shot.Base64}" } }
                        }
                    });
                    continue;
                }
                catch { }
            }

            string txt = history[i].Text;
            if (isLastUser)
            {
                if (collectedNotes.Count > 0)
                    txt += "\n\n[TOPLANAN NOTLAR]\n" + string.Join("\n", collectedNotes);
                if (loopNotes.Count > 0)
                    txt += "\n\n[SON ADIMLAR]\n" + string.Join("\n", loopNotes);
            }
            messages.Add(new { role = history[i].Role, content = txt });
        }

        var payloadWithFastTemplate = new
        {
            model,
            chat_template_kwargs = new { enable_thinking = false },
            messages,
            temperature = 0.2,
            max_tokens = MaxTokens
        };

        HttpResponseMessage resp = await SendNimRequestAsync(http, apiKey, payloadWithFastTemplate, token);
        if ((int)resp.StatusCode is 400 or 422)
        {
            resp.Dispose();
            var fallbackPayload = new
            {
                model,
                messages,
                temperature = 0.2,
                max_tokens = MaxTokens
            };
            resp = await SendNimRequestAsync(http, apiKey, fallbackPayload, token);
        }

        using (resp)
        {
            int code = (int)resp.StatusCode;
            if (code is 401 or 403)
                return (new ParsedModelReply("NIM API anahtarı geçersiz veya yetkisiz. Ayar'dan anahtarı kontrol et.", "", "alerting", "", "", [], false, []), shot);
            if (code == 404)
                return (new ParsedModelReply("Seçilen NIM modeli bulunamadı. Ayar'dan model adını kontrol et.", "", "blocked", "", "", [], false, []), shot);
            if (code == 429)
                return (new ParsedModelReply("NIM istek limiti doldu, birkaç saniye sonra tekrar dene.", "", "blocked", "", "", [], false, []), shot);

            resp.EnsureSuccessStatusCode();
            string body = await resp.Content.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(body);
            string? content = null;
            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var msg = choices[0].GetProperty("message");
                if (msg.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                    content = cEl.GetString();

                // KRİTİK: reasoning_content içindeki İngilizce düşünme metnini ASLA düz mesaj olarak kullanıcıya gösterme!
                // Yalnızca content boşsa ve reasoning_content içinde geçerli JSON nesnesi varsa JSON'u kurtar.
                if (string.IsNullOrWhiteSpace(content) &&
                    msg.TryGetProperty("reasoning_content", out var rEl) &&
                    rEl.ValueKind == JsonValueKind.String)
                {
                    string rTxt = rEl.GetString() ?? "";
                    if (FindJsonWithReply(rTxt) is not null)
                        content = rTxt;
                }
            }

            return (ParseModelOutput(content), shot);
        }
    }

    private static Task<HttpResponseMessage> SendNimRequestAsync(HttpClient http, string apiKey, object payload, CancellationToken token)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, EchoPaths.NimUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return http.SendAsync(req, token);
    }
    }

    private static string BuildScreenContext(ScreenShot shot, IntPtr echoHwnd)
    {
        string fg = ControlEngine.ForegroundTitle();
        if (string.IsNullOrWhiteSpace(fg)) fg = "(masaüstü)";
        var wins = ControlEngine.ListWindows(echoHwnd, 12).Select(w => w.Minimized ? $"{w.Title} [simge]" : w.Title).ToList();
        var (cx, cy) = ControlEngine.GetCursorPosition();
        var m = SystemModule.GetQuickMetrics();
        return $"[EKRAN & SİSTEM BAĞLAMI]\n" +
               $"Görüntü koordinat uzayı: {shot.ImgWidth}x{shot.ImgHeight} (ızgara {ControlEngine.GridStep}px; gerçek ekran {shot.ScreenWidth}x{shot.ScreenHeight})\n" +
               $"Ön plandaki pencere: {fg}\n" +
               $"Açık pencereler: {(wins.Count > 0 ? string.Join(" | ", wins) : "(yok)")}\n" +
               $"İmleç: ({cx}, {cy}) | Sistem: CPU %{m.CpuPercent}, RAM {m.RamUsedGb}/{m.RamTotalGb} GB, C: {m.DiskFreeGb} GB boş";
    }

    private async Task<List<string>> ExecuteActionsAsync(
        List<JsonElement> actions,
        ScreenShot? shot,
        IntPtr echoHwnd,
        Func<int, int, (int CssX, int CssY)> coordMapper,
        List<string> badges,
        CancellationToken token)
    {
        var results = new List<string>();
        bool needsAppFocus = actions.Any(a =>
        {
            string k = GetStr(a, "type").ToLowerInvariant();
            return k is "click" or "type" or "hotkey" or "scroll" or "drag";
        });

        if (needsAppFocus && echoHwnd != IntPtr.Zero)
        {
            ControlEngine.FocusPreviousWindow(echoHwnd);
            await Task.Delay(40, token);
        }

        foreach (var act in actions)
        {
            if (token.IsCancellationRequested || ControlEngine.EscapePressed())
            {
                results.Add("ESC ile durduruldu");
                break;
            }

            string kind = GetStr(act, "type").ToLowerInvariant();
            string label = DescribeAction(act, kind);
            StepChanged?.Invoke(label);

            try
            {
                switch (kind)
                {
                    case "popup":
                    {
                        string title = GetStr(act, "title", "Echo");
                        string message = GetStr(act, "message", GetStr(act, "text", "Merhaba!"));
                        int seconds = (int)GetNum(act, "seconds", 0);
                        PopupRequested?.Invoke(title, message, seconds);
                        badges.Add($"Pop-up: {Shorten(message, 20)}");
                        break;
                    }
                    case "notify":
                    {
                        string title = GetStr(act, "title", "Echo");
                        string message = GetStr(act, "message", GetStr(act, "text", "Bildirim"));
                        NotifyRequested?.Invoke(title, message);
                        badges.Add($"Bildirim: {Shorten(message, 20)}");
                        break;
                    }
                    case "self_control":
                    {
                        string op = GetStr(act, "op", "hide").ToLowerInvariant();
                        SelfControlRequested?.Invoke(op);
                        badges.Add($"Echo: {op}");
                        break;
                    }
                    case "open":
                    {
                        string target = GetStr(act, "target");
                        ControlEngine.OpenTarget(target);
                        badges.Add($"Açıldı: {Shorten(target, 22)}");
                        await Task.Delay(380, token);
                        break;
                    }
                    case "close_app":
                    {
                        string appName = GetStr(act, "name", GetStr(act, "target", GetStr(act, "title")));
                        int count = ControlEngine.CloseAppWindows(appName, echoHwnd);
                        badges.Add($"Kapatıldı: {Shorten(appName, 18)}");
                        results.Add($"OK ({appName}: {count} pencere kapatıldı)");
                        await Task.Delay(140, token);
                        continue;
                    }
                    case "focus":
                    {
                        string title = ControlEngine.FocusWindowByTitle(GetStr(act, "title"), echoHwnd);
                        badges.Add($"Odak: {Shorten(title, 20)}");
                        await Task.Delay(100, token);
                        break;
                    }
                    case "window_op":
                    {
                        string op = GetStr(act, "op", "restore");
                        string title = ControlEngine.WindowOperation(GetStr(act, "title"), op, echoHwnd);
                        badges.Add($"Pencere ({op}): {Shorten(title, 18)}");
                        await Task.Delay(100, token);
                        break;
                    }
                    case "move":
                    {
                        var (sx, sy) = ControlEngine.ToScreen(GetNum(act, "x"), GetNum(act, "y"), shot);
                        EmitCursor(sx, sy, false, "", coordMapper);
                        ControlEngine.Move(sx, sy);
                        break;
                    }
                    case "click":
                    {
                        var (sx, sy) = ControlEngine.ToScreen(GetNum(act, "x"), GetNum(act, "y"), shot);
                        string btn = GetStr(act, "button", "left");
                        int cnt = (int)Math.Max(1, GetNum(act, "count", 1));
                        EmitCursor(sx, sy, true, "", coordMapper);
                        await Task.Delay(45, token);
                        ControlEngine.Click(sx, sy, btn, cnt);
                        badges.Add($"Tık ({sx},{sy})");
                        break;
                    }
                    case "drag":
                    {
                        var (sx1, sy1) = ControlEngine.ToScreen(GetNum(act, "x1"), GetNum(act, "y1"), shot);
                        var (sx2, sy2) = ControlEngine.ToScreen(GetNum(act, "x2"), GetNum(act, "y2"), shot);
                        EmitCursor(sx1, sy1, true, "", coordMapper);
                        await Task.Run(() => ControlEngine.Drag(sx1, sy1, sx2, sy2), token);
                        EmitCursor(sx2, sy2, false, "", coordMapper);
                        badges.Add("Sürükle-bırak");
                        break;
                    }
                    case "scroll":
                    {
                        var (sx, sy) = ControlEngine.ToScreen(GetNum(act, "x", 640), GetNum(act, "y", 420), shot);
                        double amt = GetNum(act, "amount", 4);
                        EmitCursor(sx, sy, false, "Kaydır", coordMapper);
                        ControlEngine.Scroll(sx, sy, amt);
                        badges.Add("Kaydırıldı");
                        break;
                    }
                    case "type":
                    {
                        string txt = GetStr(act, "text");
                        await Task.Run(() => ControlEngine.TypeText(txt), token);
                        badges.Add($"Yazıldı: {Shorten(txt, 18)}");
                        break;
                    }
                    case "hotkey":
                    {
                        string keys = GetStr(act, "keys");
                        ControlEngine.Hotkey(keys);
                        badges.Add($"Tuş: {keys}");
                        break;
                    }
                    case "clipboard_set":
                    {
                        string txt = GetStr(act, "text");
                        SystemModule.SetClipboard(txt);
                        badges.Add("Panoya kopyalandı");
                        break;
                    }
                    case "save_screenshot":
                    {
                        string savedPath = SystemModule.SaveCleanScreenshot();
                        badges.Add("Ekran görüntüsü kaydedildi");
                        results.Add($"OK: {savedPath}");
                        continue;
                    }
                    case "find_file":
                    {
                        string q = GetStr(act, "query");
                        var matches = SystemModule.SearchUserFiles(q, 8);
                        badges.Add($"Dosya arama: {matches.Count} sonuç");
                        results.Add(matches.Count > 0
                            ? $"Bulunan dosyalar: {string.Join(", ", matches)}"
                            : $"'{q}' için dosya bulunamadı");
                        continue;
                    }
                    case "wait":
                    {
                        int ms = (int)Math.Clamp(GetNum(act, "ms", 350), 50, 4000);
                        await Task.Delay(ms, token);
                        break;
                    }
                    default:
                        results.Add($"Bilinmeyen aksiyon: {kind}");
                        continue;
                }

                results.Add($"OK ({label})");
                await Task.Delay(30, token);
            }
            catch (Exception ex)
            {
                results.Add($"HATA ({label}): {ex.Message}");
            }
        }
        return results;
    }

    private void EmitCursor(int sx, int sy, bool click, string label, Func<int, int, (int CssX, int CssY)> mapper)
    {
        var (cx, cy) = mapper(sx, sy);
        CursorChanged?.Invoke(true, cx, cy, click, label);
    }

    public async Task<(bool Ok, string Output)> RunPowerShellAsync(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return (false, "Boş komut.");
        lock (_sync)
        {
            if (_cmdBusy) return (false, "Başka bir PowerShell komutu hâlâ çalışıyor.");
            _cmdBusy = true;
        }

        try
        {
            string script = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; " + cmd;
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -Command \"{script.Replace("\"", "\\\"")}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return (false, "PowerShell başlatılamadı.");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            string stdout = await proc.StandardOutput.ReadToEndAsync(cts.Token);
            string stderr = await proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);

            string output = (!string.IsNullOrWhiteSpace(stdout) ? stdout : stderr).Trim();
            if (string.IsNullOrEmpty(output)) output = "Komut tamamlandı.";
            if (output.Length > 500) output = output[..500] + "...";
            EchoPaths.AppendLog($"CMD [{cmd}]: {Shorten(output, 180)}");
            return (proc.ExitCode == 0, output);
        }
        catch (OperationCanceledException)
        {
            return (false, "Komut 25 saniyede tamamlanmadı ve durduruldu.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            lock (_sync) _cmdBusy = false;
        }
    }

    private static string DescribeAction(JsonElement act, string kind) => kind switch
    {
        "popup" => $"Pop-up açılıyor: {Shorten(GetStr(act, "message", "Merhaba!"), 22)}",
        "notify" => "Bildirim gönderiliyor...",
        "self_control" => $"Echo kontrol: {GetStr(act, "op")}",
        "open" => $"Açılıyor: {Shorten(GetStr(act, "target"), 28)}",
        "close_app" => $"Uygulama kapatılıyor: {Shorten(GetStr(act, "name", GetStr(act, "target")), 22)}",
        "focus" => $"Pencere öne getiriliyor: {Shorten(GetStr(act, "title"), 24)}",
        "window_op" => $"Pencere işlemi: {GetStr(act, "op")}",
        "click" => $"Tıklanıyor ({(int)GetNum(act, "x")}, {(int)GetNum(act, "y")})",
        "move" => $"İmleç taşınıyor ({(int)GetNum(act, "x")}, {(int)GetNum(act, "y")})",
        "drag" => "Sürükleniyor...",
        "scroll" => "Ekran kaydırılıyor...",
        "type" => $"Yazılıyor: {Shorten(GetStr(act, "text"), 22)}",
        "hotkey" => $"Kısayol: {GetStr(act, "keys")}",
        "clipboard_set" => "Panoya kopyalanıyor...",
        "save_screenshot" => "Ekran görüntüsü kaydediliyor...",
        "find_file" => $"Dosya aranıyor: {Shorten(GetStr(act, "query"), 20)}",
        "wait" => "Bekleniyor...",
        _ => "İşleniyor..."
    };

    private static string GetStr(JsonElement el, string prop, string fallback = "") =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? fallback) : fallback;

    private static double GetNum(JsonElement el, string prop, double fallback = 0) =>
        el.TryGetProperty(prop, out var v) && v.TryGetDouble(out double d) ? d : fallback;

    private static string Shorten(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}

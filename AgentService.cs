using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EchoApp;

public sealed record ParsedModelReply(
    string Reply,
    string State,
    string Shape,
    string Cmd,
    List<JsonElement> Actions,
    bool Continue,
    List<string> ExecutedBadges);

public sealed class AgentService
{
    public const int MaxAgentSteps = 6;
    public const int MaxTokens = 1500;

    private static readonly HashSet<string> ValidStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "idle", "greeting", "curious", "thinking", "working",
        "alerting", "finished", "blocked", "drowsy"
    };

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(12)
    })
    {
        Timeout = TimeSpan.FromSeconds(42)
    };

    private readonly List<(string Role, string Text)> _history = new();
    private readonly object _sync = new();
    private CancellationTokenSource? _activeCts;
    private bool _cmdBusy;

    public event Action<string>? StepChanged;
    public event Action<bool, int, int, bool, string>? CursorChanged;
    public event Action<bool>? AuraChanged;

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
            return new ParsedModelReply("Model boş yanıt döndürdü.", "blocked", "", "", [], false, []);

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
                return new ParsedModelReply(salvaged, "idle", "", "", [], false, []);
            }

            string plain = Regex.Replace(text, @"```(?:json)?", "", RegexOptions.IgnoreCase).Trim('`', ' ', '\n', '\r', '\t');
            if (string.IsNullOrEmpty(plain))
                return new ParsedModelReply("Model düşünme aşamasında takıldı; lütfen tekrar yaz.", "blocked", "", "", [], false, []);
            if (plain.Length > 700) plain = plain[..700];
            return new ParsedModelReply(plain, "idle", "", "", [], false, []);
        }

        var obj = foundObj.Value;
        string reply = obj.TryGetProperty("reply", out var rProp) && rProp.ValueKind == JsonValueKind.String
            ? (rProp.GetString() ?? "").Trim()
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

        return new ParsedModelReply(reply, state, shape, cmd, actions, cont, []);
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
                                (doc.RootElement.TryGetProperty("reply", out _) || doc.RootElement.TryGetProperty("actions", out _)))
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

    private static bool IsPureSimpleOpenRequest(string userText)
    {
        string t = userText.Trim().ToLowerInvariant();
        if (Regex.IsMatch(t, @"\b(ve|sonra|gir|yaz|ara|tıkla|seç|oynat|indir|kapat)\b"))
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
                return new ParsedModelReply("Önceki işlemi hâlâ yürütüyorum; bitmesini bekle veya Durdur'a bas.", "thinking", "", "", [], false, []);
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
                return new ParsedModelReply("NVIDIA NIM API anahtarı girilmemiş. Üstteki Ayar butonundan nvapi-... anahtarını kaydet.", "alerting", "", "", [], false, []);

            List<(string Role, string Text)> snapshot;
            lock (_sync)
            {
                _history.Add(("user", userText));
                while (_history.Count > 12) _history.RemoveAt(0);
                snapshot = new List<(string Role, string Text)>(_history);
            }
            EchoPaths.AppendLog($"Kullanıcı: {userText}");

            var loopNotes = new List<string>();
            ParsedModelReply? finalReply = null;
            bool pureOpen = IsPureSimpleOpenRequest(userText);

            for (int step = 0; step < MaxAgentSteps; step++)
            {
                if (token.IsCancellationRequested || ControlEngine.EscapePressed())
                {
                    finalReply = new ParsedModelReply("İşlem durduruldu.", "idle", "", "", [], false, allBadges);
                    break;
                }

                StepChanged?.Invoke(step == 0
                    ? (includeScreen ? "Ekran okunuyor ve düşünülüyor..." : "Düşünüyor...")
                    : $"Ekran doğrulanıyor (Adım {step + 1}/{MaxAgentSteps})...");

                var (parsed, shot) = await CallNimOnceAsync(
                    resolvedKey, resolvedModel, snapshot, includeScreen, echoHwnd, loopNotes, customHttp ?? SharedHttp, token);

                if (parsed.Actions.Count == 0)
                {
                    finalReply = parsed with { ExecutedBadges = allBadges };
                    break;
                }

                AuraChanged?.Invoke(true);
                var stepResults = await ExecuteActionsAsync(parsed.Actions, shot, echoHwnd, coordMapper, allBadges, token);
                EchoPaths.AppendLog($"Adım {step + 1}: {string.Join("; ", stepResults)}");

                if (token.IsCancellationRequested || ControlEngine.EscapePressed())
                {
                    finalReply = new ParsedModelReply("Kontrol durduruldu.", "idle", "", "", [], false, allBadges);
                    break;
                }

                // Kullanıcı sadece "Google Chrome aç" gibi tekil açılış istediyse ikinci tura girip takılma!
                bool onlyOpenAction = parsed.Actions.Count == 1 &&
                                      parsed.Actions[0].TryGetProperty("type", out var tp) &&
                                      string.Equals(tp.GetString(), "open", StringComparison.OrdinalIgnoreCase);

                if (parsed.Continue && !(pureOpen && onlyOpenAction) && step < MaxAgentSteps - 1)
                {
                    StepChanged?.Invoke($"Adım {step + 1} tamamlandı ✓ — yeni ekran kontrol ediliyor...");
                    loopNotes.Add($"Adım {step + 1} uygulandı: {string.Join("; ", stepResults)}. Şimdi güncel ekran görüntüsüne bak: hedef tamamlandıysa \"actions\": [], \"continue\": false ile bitir; profil seçimi gibi kullanıcı kararı gerekiyorsa sormak için bitir.");
                    await Task.Delay(260, token);
                    continue;
                }

                string finalMsg = string.IsNullOrWhiteSpace(parsed.Reply) ? "Tamamlandı." : parsed.Reply;
                string finalState = parsed.State == "idle" || parsed.State == "working" ? "finished" : parsed.State;
                finalReply = new ParsedModelReply(finalMsg, finalState, parsed.Shape, parsed.Cmd, [], false, allBadges);
                break;
            }

            finalReply ??= new ParsedModelReply("Adım sınırına ulaşıldı, kontrol tamamlandı.", "finished", "", "", [], false, allBadges);

            // Geçmişi JSON formatında tut ki model sonraki mesajlarda formatı asla şaşırmasın
            string assistantJson = JsonSerializer.Serialize(new
            {
                reply = finalReply.Reply,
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
            EchoPaths.AppendLog($"Echo: {finalReply.Reply}");
            return finalReply;
        }
        catch (OperationCanceledException)
        {
            if (token.IsCancellationRequested)
                return new ParsedModelReply("İşlem iptal edildi.", "idle", "", "", [], false, allBadges);
            EchoPaths.AppendLog("NIM zaman aşımı.");
            return new ParsedModelReply("NIM yanıtı zaman aşımına uğradı (42 sn). Tekrar deneyebilirsin.", "blocked", "", "", [], false, allBadges);
        }
        catch (Exception ex)
        {
            EchoPaths.AppendLog($"NIM hata: {ex.Message}");
            string msg = ex.Message.Length > 130 ? ex.Message[..130] : ex.Message;
            return new ParsedModelReply($"Bağlantı hatası: {msg}", "blocked", "", "", [], false, allBadges);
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

    private static async Task<(ParsedModelReply Parsed, ScreenShot? Shot)> CallNimOnceAsync(
        string apiKey,
        string model,
        List<(string Role, string Text)> history,
        bool includeScreen,
        IntPtr echoHwnd,
        List<string> loopNotes,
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
                    shot = ControlEngine.CaptureScreen(maxWidth: 1600, drawGrid: true, jpegQuality: 80);
                    string ctx = BuildScreenContext(shot, echoHwnd);
                    var sb = new StringBuilder();
                    sb.Append(history[i].Text).Append("\n\n").Append(ctx);
                    if (loopNotes.Count > 0)
                        sb.Append("\n\n[YÜRÜTME GEÇMİŞİ]\n").Append(string.Join("\n", loopNotes));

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
            if (isLastUser && loopNotes.Count > 0)
                txt += "\n\n[YÜRÜTME GEÇMİŞİ]\n" + string.Join("\n", loopNotes);
            messages.Add(new { role = history[i].Role, content = txt });
        }

        var payload = new
        {
            model,
            messages,
            temperature = 0.25,
            max_tokens = MaxTokens
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, EchoPaths.NimUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var resp = await http.SendAsync(req, token);
        int code = (int)resp.StatusCode;
        if (code is 401 or 403)
            return (new ParsedModelReply("NIM API anahtarı geçersiz veya yetkisiz. Ayar'dan anahtarı kontrol et.", "alerting", "", "", [], false, []), shot);
        if (code == 404)
            return (new ParsedModelReply("Seçilen NIM modeli bulunamadı. Ayar'dan model adını kontrol et.", "blocked", "", "", [], false, []), shot);
        if (code == 429)
            return (new ParsedModelReply("NIM istek limiti doldu, birkaç saniye sonra tekrar dene.", "blocked", "", "", [], false, []), shot);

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
            if (string.IsNullOrWhiteSpace(content) &&
                msg.TryGetProperty("reasoning_content", out var rEl) && rEl.ValueKind == JsonValueKind.String)
                content = rEl.GetString();
        }

        return (ParseModelOutput(content), shot);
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
            await Task.Delay(45, token);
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
                    case "open":
                    {
                        string target = GetStr(act, "target");
                        ControlEngine.OpenTarget(target);
                        badges.Add($"Açıldı: {Shorten(target, 22)}");
                        await Task.Delay(420, token);
                        break;
                    }
                    case "focus":
                    {
                        string title = ControlEngine.FocusWindowByTitle(GetStr(act, "title"), echoHwnd);
                        badges.Add($"Odak: {Shorten(title, 20)}");
                        await Task.Delay(120, token);
                        break;
                    }
                    case "window_op":
                    {
                        string op = GetStr(act, "op", "restore");
                        string title = ControlEngine.WindowOperation(GetStr(act, "title"), op, echoHwnd);
                        badges.Add($"Pencere ({op}): {Shorten(title, 18)}");
                        await Task.Delay(120, token);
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
                        await Task.Delay(55, token);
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
                        double amt = GetNum(act, "amount", 3);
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
                await Task.Delay(35, token);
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
        "open" => $"Açılıyor: {Shorten(GetStr(act, "target"), 28)}",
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

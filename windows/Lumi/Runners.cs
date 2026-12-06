using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Lumi;

/// Finds a command-line tool: on Windows its .exe or npm's .cmd, elsewhere the plain name.
public static class Tools
{
    public static string? Find(string name, params string[] extra)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>(extra);
        if (OperatingSystem.IsWindows())
        {
            candidates.Add(Path.Combine(home, ".local", "bin", name + ".exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", name + ".cmd"));
        }
        else
        {
            // An app started from the desktop doesn't get the shell's PATH, so look where installers put tools.
            candidates.Add(Path.Combine(home, ".local", "bin", name));
            candidates.Add(Path.Combine(home, ".npm-global", "bin", name));
            candidates.Add(Path.Combine(home, ".bun", "bin", name));
            candidates.Add("/usr/local/bin/" + name);
            candidates.Add("/usr/bin/" + name);
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            if (OperatingSystem.IsWindows())
            {
                candidates.Add(Path.Combine(dir.Trim(), name + ".exe"));
                candidates.Add(Path.Combine(dir.Trim(), name + ".cmd"));
            }
            else
            {
                candidates.Add(Path.Combine(dir.Trim(), name));
            }
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    /// Opens a terminal window running a command: cmd on Windows, the desktop's own terminal on Linux.
    public static void OpenTerminal(string binary, string arguments)
    {
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"\"{binary}\" {arguments}\"") { UseShellExecute = true });
            return;
        }
        var command = $"'{binary}' {arguments}; echo; read -p 'Enter…' _";
        foreach (var (terminal, flag) in new[] { ("x-terminal-emulator", "-e"), ("gnome-terminal", "--"), ("konsole", "-e"),
                     ("xfce4-terminal", "-x"), ("kgx", "--"), ("ptyxis", "--"), ("xterm", "-e") })
        {
            var path = Find(terminal);
            if (path == null) continue;
            var psi = new ProcessStartInfo(path) { UseShellExecute = false };
            foreach (var part in flag.Split(' ')) psi.ArgumentList.Add(part);
            psi.ArgumentList.Add("bash");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
            Process.Start(psi);
            return;
        }
    }
}

/// Runs the local `claude` CLI in print mode and streams the reply text.
public sealed class ClaudeRunner
{
    public static readonly string SystemPrompt =
        $"You were called from a Spotlight-style quick bar on {(OperatingSystem.IsWindows() ? "Windows" : "Linux")}. " +
        "Answer briefly and to the point, in the language of the question. Use Markdown only for lists, bold and code.";

    private Process? _process;
    private string? _sessionId;

    /// The native installer's claude(.exe) in ~/.local/bin, else whatever PATH finds (npm installs a .cmd on Windows).
    public static string? Binary { get; } = Tools.Find("claude");

    public void Reset()
    {
        Cancel();
        _sessionId = null;
    }

    public void Cancel()
    {
        try { _process?.Kill(true); } catch { }
        _process = null;
    }

    /// The callbacks run on the UI thread through `post`.
    public void Ask(string question, Action<Action> post, Action<string> onText, Action<string?> onDone,
        string? roleInstruction = null, bool allowWeb = false)
    {
        Cancel();
        if (Binary == null)
        {
            onDone(S.ErrNoClaude);
            return;
        }

        var psi = new ProcessStartInfo(Binary)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        // The question goes in on stdin, so no shell (claude.cmd) ever parses it.
        foreach (var a in new[]
                 {
                     "-p", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
                     "--append-system-prompt", RolePreset.AppendInstruction(SystemPrompt, roleInstruction),
                 })
            psi.ArgumentList.Add(a);
        AddToolArguments(psi, allowWeb);
        var model = Settings.Shared.ClaudeModel;
        if (model.Id != "") { psi.ArgumentList.Add("--model"); psi.ArgumentList.Add(model.Id); }
        if (_sessionId != null) { psi.ArgumentList.Add("--resume"); psi.ArgumentList.Add(_sessionId); }

        Process p;
        try
        {
            p = Process.Start(psi)!;
        }
        catch (Exception e)
        {
            onDone(S.ErrStart(e.Message));
            return;
        }
        _process = p;
        // Writing from a background task: a CLI that dies at once closes the pipe, and a big prompt
        // would otherwise block the UI thread or throw on the write.
        var stdin = p.StandardInput;
        Task.Run(() =>
        {
            try { stdin.Write(question); stdin.Close(); }
            catch { /* the CLI is gone; its exit reports the failure */ }
        });
        p.ErrorDataReceived += (_, _) => { };
        p.BeginErrorReadLine();

        Task.Run(() =>
        {
            var streamed = false;
            string? error = null;
            string? line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                JsonNode? obj;
                try { obj = JsonNode.Parse(line); } catch { continue; }
                var type = (string?)obj?["type"];
                if (type == "system" && obj?["session_id"] is JsonNode sid)
                {
                    var id = (string?)sid;
                    post(() => { if (_process == p) _sessionId = id; });
                }
                else if (type == "stream_event"
                         && (string?)obj?["event"]?["delta"]?["type"] == "text_delta"
                         && (string?)obj?["event"]?["delta"]?["text"] is string piece)
                {
                    streamed = true;
                    post(() => { if (_process != p) return; onText(piece); });
                }
                else if (type == "assistant" && obj?["message"]?["content"] is JsonArray content)
                {
                    var text = string.Concat(content.Select(c => (string?)c?["text"] ?? ""));
                    if (obj?["error"] != null) error = text;
                    else if (!streamed && text.Length > 0) post(() => { if (_process != p) return; onText(text); });
                    else if (streamed && text.Length > 0) post(() => { if (_process != p) return; onText("\n\n"); });
                }
                else if (type == "result" && (bool?)obj?["is_error"] == true && error == null)
                {
                    error = (string?)obj?["result"] ?? S.ErrClaude;
                }
            }
            p.WaitForExit();
            post(() =>
            {
                if (_process != p) return; // cancelled or replaced
                _process = null;
                if (error != null && (error.Contains("authenticate", StringComparison.OrdinalIgnoreCase) || error.Contains("login", StringComparison.OrdinalIgnoreCase)))
                    onDone(S.ErrNotLoggedIn);
                else if (error != null)
                    onDone(error);
                else if (p.ExitCode != 0)
                    onDone(S.ErrClaude); // killed or crashed mid-answer: the partial text stays, but the run is an error
                else
                    onDone(null);
            });
        });
    }

    internal static void AddToolArguments(ProcessStartInfo startInfo, bool allowWeb = false)
    {
        const string webTools = "WebSearch,WebFetch";
        startInfo.ArgumentList.Add("--strict-mcp-config");
        startInfo.ArgumentList.Add("--tools");
        startInfo.ArgumentList.Add(allowWeb ? webTools : "");
        if (allowWeb)
        {
            startInfo.ArgumentList.Add("--allowedTools");
            startInfo.ArgumentList.Add(webTools);
        }
    }
}

/// Streams a chat completion from an OpenAI-compatible endpoint, keeping the conversation for follow-ups.
public sealed class ApiRunner
{
    // No whole-request timeout: a long answer is normal. A stream that stops sending is caught per read instead.
    // .NET refuses HTTPS-to-HTTP redirects. For loopback HTTP, also prevent redirects and proxies
    // from taking an unencrypted request outside the machine.
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly HttpClient LoopbackHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient? _http;

    /// How long the stream may stay silent — before the headers or between tokens — before it counts as dead.
    /// Generous on purpose: an Ollama model that thinks before answering can be quiet for a while.
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(90);

    /// A cold Ollama start loads the model into memory first, which can take minutes past the usual deadline.
    private static TimeSpan StallFor(Connection c) =>
        Ollama.IsOllama(c.BaseUrl) ? TimeSpan.FromMinutes(10) : Stall;

    private CancellationTokenSource? _cts;
    private readonly List<(string Role, string Content)> _history = new();

    public ApiRunner() { }

    internal ApiRunner(HttpClient http) => _http = http;

    public void Reset()
    {
        Cancel();
        _history.Clear();
    }

    public void Cancel()
    {
        _cts?.Cancel();
        _cts = null;
    }

    public void Ask(string question, Connection c, Action<Action> post, Action<string> onText, Action<string?> onDone, string? roleInstruction = null)
    {
        Cancel();
        if (!Connection.TryGetApiBaseUri(c.BaseUrl, out var baseUri))
        {
            onDone(AnswerText.ApiAddressRequirement);
            return;
        }
        var cts = new CancellationTokenSource();
        _cts = cts;
        // The question joins the history only with its answer, so a failed try never repeats in it.
        var messages = new JsonArray();
        // Lumi's own Ollama models carry their own prompt; sending ours would replace it.
        var ownModel = Ollama.IsOllama(c.BaseUrl) && c.Model.StartsWith("lumi", StringComparison.OrdinalIgnoreCase);
        if (!ownModel || !string.IsNullOrWhiteSpace(roleInstruction))
        {
            var baseline = ownModel ? LumiModels.SystemFor(OperatingSystem.IsWindows() ? "Windows" : "Linux") : ClaudeRunner.SystemPrompt;
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = RolePreset.AppendInstruction(baseline, roleInstruction) });
        }
        foreach (var (role, content) in _history) messages.Add(new JsonObject { ["role"] = role, ["content"] = content });
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = question });
        var body = new JsonObject { ["model"] = c.Model, ["messages"] = messages, ["stream"] = true };
        // Thinking models in Ollama (Qwen 3.5 and the like) think first and answer 20–30 seconds later;
        // a quick bar wants the answer, so local Ollama models skip it.
        if (Ollama.IsOllama(c.BaseUrl)) body["reasoning_effort"] = "none";

        Task.Run(async () =>
        {
            var reply = new StringBuilder();
            var stallTime = StallFor(c);
            // A callback from a request that was stopped or replaced must not touch the bar or the history.
            bool Current() => !cts.IsCancellationRequested && _cts == cts;
            void Post(Action a) => post(() => { if (Current()) a(); });
            // Every read gets the same deadline, so a stream that goes quiet ends in an error instead of
            // "thinking" forever; linked to cts, so Esc still stops it at once.
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            try
            {
                var endpoint = new UriBuilder(baseUri)
                {
                    Path = baseUri.AbsolutePath.TrimEnd('/') + "/chat/completions",
                    Fragment = "",
                };
                var localHttp = baseUri.Scheme == Uri.UriSchemeHttp;
                // Local services may listen on IPv4 only. Preserve the hostname for TLS.
                if (localHttp && baseUri.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                    endpoint.Host = "127.0.0.1";
                var url = endpoint.Uri;
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                };
#if LUMI_LINUX
                var key = c.KeyInSecretStore ? await LinuxSecrets.LookupAsync(c.Id, stall.Token) : c.Key ?? "";
#else
                var key = c.Key ?? "";
#endif
                if (GigaChat.Handles(url.AbsoluteUri))
                {
                    stall.CancelAfter(stallTime);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GigaChat.TokenAsync(c, key, stall.Token));
                }
                else if (key.Length > 0)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                // Yandex reads the folder from "gpt://<folder>/<model>"; the OpenAI SDK sends it as the project too.
                if (c.Model.StartsWith("gpt://"))
                    request.Headers.TryAddWithoutValidation("OpenAI-Project", c.Model.Substring(6).Split('/')[0]);

                stall.CancelAfter(stallTime);
                var http = _http ?? (localHttp ? LoopbackHttp : SharedHttp);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                if (!response.IsSuccessStatusCode)
                {
                    var text = await response.Content.ReadAsStringAsync(stall.Token);
                    var message = ErrorMessage(c, (int)response.StatusCode, text);
                    // Ollama answers 404 for a model name it doesn't have; say which ones it does have.
                    if ((int)response.StatusCode == 404 && Ollama.IsOllama(c.BaseUrl)
                        && await Ollama.ModelsAsync() is { Count: > 0 } installed && !installed.Contains(c.Model))
                        message = S.ErrOllamaModel(c.Model, string.Join(", ", installed));
                    Post(() => onDone(message));
                    return;
                }

                using var stream = await response.Content.ReadAsStreamAsync(stall.Token);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (true)
                {
                    stall.CancelAfter(stallTime);
                    var line = await reader.ReadLineAsync(stall.Token);
                    if (line == null) break;
                    if (!line.StartsWith("data:")) continue;
                    var payload = line.Substring(5).Trim();
                    if (payload == "[DONE]") break;
                    JsonNode? obj;
                    try { obj = JsonNode.Parse(payload); }
                    catch { continue; }
                    // Services such as OpenRouter report a failure after the 200 as an "error" event in the stream.
                    if (obj?["error"] is JsonNode streamError)
                    {
                        var detail = (streamError is JsonObject o ? (string?)o["message"] : null) ?? streamError.ToJsonString();
                        Post(() => onDone(S.ErrStream(c.Name, detail)));
                        return;
                    }
                    var piece = (string?)obj?["choices"]?[0]?["delta"]?["content"];
                    if (string.IsNullOrEmpty(piece)) continue;
                    reply.Append(piece);
                    Post(() => onText(piece));
                }
                if (string.IsNullOrWhiteSpace(reply.ToString()))
                {
                    Post(() => onDone(S.ErrEmpty(c.Name)));
                    return;
                }
                var full = reply.ToString();
                Post(() =>
                {
                    _history.Add(("user", question));
                    _history.Add(("assistant", full));
                    onDone(null);
                });
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // The person stopped it: nothing to report, and no state to touch.
            }
            catch (OperationCanceledException)
            {
                // The stream stayed silent past the deadline: the connection is dead, not just slow.
                Post(() => onDone(S.ErrStall(c.Name)));
            }
            catch (GigaChat.KeyRefused refused)
            {
                Post(() => onDone(ErrorMessage(c, refused.Status, refused.Body)));
            }
            catch (HttpRequestException e) when (e.InnerException is System.Security.Authentication.AuthenticationException)
            {
                Post(() => onDone(S.ErrCert(c.Name)));
            }
            catch (Exception e)
            {
                var hint = c.BaseUrl.Contains("localhost") ? S.ErrLocalHint : "";
                Post(() => onDone(S.ErrConnect(c.Name, e.Message) + hint));
            }
        });
    }

    private static bool IsBlock(string text) =>
        new[] { "security policy", "cloudflare", "blocked", "region", "country", "unsupported_country", "location is not supported" }
            .Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

    private static string ErrorMessage(Connection c, int status, string body)
    {
        string detail;
        try
        {
            var json = JsonNode.Parse(body);
            detail = (string?)json?["error"]?["message"] ?? (json?["error"] is JsonValue v ? v.ToString() : body);
        }
        catch
        {
            detail = body.Length > 300 ? body.Substring(0, 300) : body;
        }
        return status switch
        {
            // A 403 from a firewall (Cloudflare, a country block) arrives before any key check.
            403 when IsBlock(detail + " " + body) => S.ErrBlocked(c.Name, detail.Contains('<') ? "Cloudflare" : detail),
            401 or 403 => S.ErrKey(c.Name, status.ToString(), detail),
            404 => S.Err404(c.Name, detail),
            429 => S.Err429(c.Name, detail),
            _ => S.ErrStatus(c.Name, status.ToString(), detail),
        };
    }
}

/// GigaChat trades the authorization key for a 30-minute access token before each chat; tokens are reused until they expire.
public static class GigaChat
{
    private const string AuthUrl = "https://ngw.devices.sberbank.ru:9443/api/v2/oauth";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly Dictionary<Guid, (string Token, DateTimeOffset Expires)> Tokens = new();

    public sealed class KeyRefused : Exception
    {
        public int Status { get; }
        public string Body { get; }
        public KeyRefused(int status, string body) { Status = status; Body = body; }
    }

    public static bool Handles(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        var host = u.IdnHost.ToLowerInvariant();
        return host == "api.giga.chat" || host == "ngw.devices.sberbank.ru";
    }

    public static async Task<string> TokenAsync(Connection c, string key, CancellationToken token)
    {
        lock (Tokens)
        {
            if (Tokens.TryGetValue(c.Id, out var cached) && cached.Expires - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(1))
                return cached.Token;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, AuthUrl)
        {
            Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("scope", "GIGACHAT_API_PERS") }),
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Basic " + key);
        request.Headers.Add("RqUID", Guid.NewGuid().ToString());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await Http.SendAsync(request, token);
        var body = await response.Content.ReadAsStringAsync(token);
        string? access = null;
        long expiresMs = 0;
        try
        {
            var json = JsonNode.Parse(body);
            access = (string?)json?["access_token"];
            expiresMs = (long?)json?["expires_at"] ?? 0;
        }
        catch
        {
        }
        if (!response.IsSuccessStatusCode || access == null)
            throw new KeyRefused(response.IsSuccessStatusCode ? 401 : (int)response.StatusCode, body);
        var expires = expiresMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(expiresMs) : DateTimeOffset.UtcNow.AddMinutes(25);
        lock (Tokens) Tokens[c.Id] = (access, expires);
        return access;
    }
}

/// Runs Codex CLI (`codex exec`) read-only on the person's own ChatGPT login and returns its answer.
/// Codex sends the answer whole; follow-ups carry the conversation in the prompt.
public sealed class CodexRunner
{
    private Process? _process;
    private readonly List<(string Question, string Answer)> _history = new();

    /// npm puts codex.cmd in %APPDATA%\npm on Windows; otherwise wherever Tools.Find looks.
    public static string? Binary => Tools.Find("codex");

    private static string WorkFolder
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lumi", "codex");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public void Reset()
    {
        Cancel();
        _history.Clear();
    }

    public void Cancel()
    {
        try { _process?.Kill(true); } catch { }
        _process = null;
    }

    public void Ask(string question, Action<Action> post, Action<string> onText, Action<string?> onDone, string? roleInstruction = null)
    {
        Cancel();
        var binary = Binary;
        if (binary == null)
        {
            onDone(S.ErrNoCodex);
            return;
        }

        var input = new StringBuilder(RolePreset.AppendInstruction(ClaudeRunner.SystemPrompt + " Do not run commands or read files; just answer.", roleInstruction)).Append("\n\n");
        foreach (var (q, a) in _history) input.Append($"User: {q}\n\nAssistant: {a}\n\n");
        input.Append(_history.Count == 0 ? question : "User: " + question);

        var psi = new ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = WorkFolder,
        };
        foreach (var a in new[] { "exec", "--json", "--skip-git-repo-check", "--ephemeral", "--sandbox", "read-only", "--cd", WorkFolder, "-" })
            psi.ArgumentList.Add(a);

        Process p;
        try
        {
            p = Process.Start(psi)!;
        }
        catch (Exception e)
        {
            onDone(S.ErrCodex(e.Message));
            return;
        }
        _process = p;
        // Writing from a background task: codex may exit at once (not logged in) and close the pipe,
        // and the prompt carries the whole conversation, so a synchronous write would block the UI.
        var payload = input.ToString();
        var stdin = p.StandardInput;
        Task.Run(() =>
        {
            try { stdin.Write(payload); stdin.Close(); }
            catch { /* the CLI is gone; its exit reports the failure */ }
        });
        p.ErrorDataReceived += (_, _) => { };
        p.BeginErrorReadLine();

        Task.Run(() =>
        {
            var reply = new StringBuilder();
            string? error = null;
            string? line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                JsonNode? obj;
                try { obj = JsonNode.Parse(line); } catch { continue; }
                switch ((string?)obj?["type"])
                {
                    case "item.completed" when ((string?)obj?["item"]?["type"] == "agent_message"):
                        var text = (string?)obj?["item"]?["text"];
                        if (string.IsNullOrEmpty(text)) break;
                        var piece = reply.Length == 0 ? text : "\n\n" + text;
                        reply.Append(piece);
                        post(() => { if (_process != p) return; onText(piece); });
                        break;
                    case "turn.failed":
                        error = (obj?["error"] is JsonObject e ? (string?)e["message"] : null) ?? error;
                        break;
                    case "error":
                        error = (string?)obj?["message"] ?? error;
                        break;
                }
            }
            p.WaitForExit();
            var full = reply.ToString();
            post(() =>
            {
                if (_process != p) return; // cancelled or replaced
                _process = null;
                var message = error ?? "";
                if (new[] { "login", "logged in", "auth", "401", "unauthorized" }.Any(k => message.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    onDone(S.ErrCodexLogin);
                else if (error != null)
                    onDone(S.ErrCodex(error));
                else if (p.ExitCode != 0)
                    onDone(S.ErrCodex("exit " + p.ExitCode)); // killed or crashed mid-answer: no truncated reply in the history
                else if (full.Length == 0)
                    onDone(S.ErrEmpty("Codex"));
                else
                {
                    _history.Add((question, full));
                    onDone(null);
                }
            });
        });
    }
}

/// Streams OpenCode's JSONL output using the model configured in the CLI.
public sealed class OpenCodeRunner
{
    private readonly Func<ProcessStartInfo?> _startInfo;
    private readonly List<(string Question, string Answer)> _history = new();
    // Requests and callbacks are serialized by the caller's UI dispatcher.
    private Process? _process;
    private long _requestId;

    public OpenCodeRunner() : this(CreateStartInfo) { }

    internal OpenCodeRunner(Func<ProcessStartInfo?> startInfo) => _startInfo = startInfo;

    public void Reset()
    {
        Cancel();
        _history.Clear();
    }

    public void Cancel()
    {
        ++_requestId;
        var process = _process;
        _process = null;
        if (process != null) TryKill(process);
    }

    private static void TryKill(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static ProcessStartInfo? CreateStartInfo()
    {
        var binary = Tools.Find("opencode");
        if (binary == null) return null;

        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lumi", "opencode");
        Directory.CreateDirectory(dir);
        var info = new ProcessStartInfo(binary) { WorkingDirectory = dir };
        if (OperatingSystem.IsWindows() && binary.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            info.Environment["LUMI_OPENCODE_BIN"] = Path.GetFullPath(binary);
            info.Arguments = "/d /v:off /s /c \"\"%LUMI_OPENCODE_BIN%\" run --format json\"";
        }
        else
        {
            info.ArgumentList.Add("run");
            info.ArgumentList.Add("--format");
            info.ArgumentList.Add("json");
        }
        info.Environment["OPENCODE_PERMISSION"] = "{\"*\":\"deny\"}";
        return info;
    }

    public void Ask(string question, Action<Action> post, Action<string> onChunk, Action<string?> onDone, string? roleInstruction = null)
    {
        Cancel();
        var id = _requestId;
        Process process;
        try
        {
            var info = _startInfo();
            if (info == null)
            {
                post(() => { if (_requestId == id) onDone(AnswerText.ErrNoOpenCode); });
                return;
            }

            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardInput = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.StandardInputEncoding = new UTF8Encoding(false);
            info.StandardOutputEncoding = Encoding.UTF8;
            info.StandardErrorEncoding = Encoding.UTF8;
            process = Process.Start(info) ?? throw new InvalidOperationException(AnswerText.OpenCodeTitle);
        }
        catch (Exception e)
        {
            post(() => { if (_requestId == id) onDone(AnswerText.ErrOpenCode(e.Message)); });
            return;
        }

        _process = process;
        var input = new StringBuilder(RolePreset.AppendInstruction(ClaudeRunner.SystemPrompt + " Answer directly without using tools.", roleInstruction)).Append("\n\n");
        foreach (var (q, a) in _history) input.Append($"User: {q}\n\nAssistant: {a}\n\n");
        input.Append("User: ").Append(question);
        var prompt = input.ToString();
        _ = Task.Run(async () =>
        {
            var reply = new StringBuilder();
            string? error = null;
            using (process)
            {
                try
                {
                    var write = WriteInputAsync(process.StandardInput, prompt);
                    var stderr = DrainStderrAsync(process.StandardError);
                    try
                    {
                        while (await process.StandardOutput.ReadLineAsync() is { } line)
                        {
                            var (chunk, failure) = ParseEvent(line);
                            error ??= failure;
                            if (string.IsNullOrEmpty(chunk)) continue;
                            var piece = reply.Length == 0 ? chunk : "\n\n" + chunk;
                            reply.Append(piece);
                            post(() =>
                            {
                                if (_requestId == id && _process == process) onChunk(piece);
                            });
                        }
                    }
                    catch (IOException e)
                    {
                        error ??= e.Message;
                        TryKill(process);
                    }

                    await process.WaitForExitAsync();
                    var diagnostics = await stderr;
                    var inputError = await write;
                    if (process.ExitCode != 0)
                    {
                        var detail = error ?? (diagnostics.Length > 0 ? diagnostics : inputError);
                        error = AnswerText.ErrOpenCode(detail == null ? $"exit {process.ExitCode}" : $"exit {process.ExitCode}: {detail}");
                    }
                    else if ((error ?? inputError) is { } failure)
                        error = AnswerText.ErrOpenCode(failure);
                    else if (string.IsNullOrWhiteSpace(reply.ToString()))
                        error = diagnostics.Length > 0 ? AnswerText.ErrOpenCode(diagnostics) : S.ErrEmpty(AnswerText.OpenCodeTitle);
                }
                catch (Exception e)
                {
                    TryKill(process);
                    error = AnswerText.ErrOpenCode(e.Message);
                }
            }

            post(() =>
            {
                if (_requestId != id || _process != process) return;
                _process = null;
                if (error == null) _history.Add((question, reply.ToString()));
                onDone(error);
            });
        });
    }

    private static async Task<string?> WriteInputAsync(StreamWriter stdin, string prompt)
    {
        try
        {
            await using (stdin)
                await stdin.WriteAsync(prompt);
            return null;
        }
        catch (IOException e) { return e.Message; }
    }

    private static async Task<string> DrainStderrAsync(StreamReader stderr)
    {
        var tail = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            int count;
            while ((count = await stderr.ReadAsync(buffer, 0, buffer.Length)) != 0)
            {
                tail.Append(buffer, 0, count);
                if (tail.Length > buffer.Length) tail.Remove(0, tail.Length - buffer.Length);
            }
        }
        catch (IOException e) { return e.Message; }
        return tail.ToString().Trim();
    }

    internal static (string? Text, string? Error) ParseEvent(string line)
    {
        try
        {
            var obj = JsonNode.Parse(line) as JsonObject;
            if (StringValue(obj?["type"]) == "text" && obj?["part"] is JsonObject part)
                return (StringValue(part["text"]), null);
            if (StringValue(obj?["type"]) == "error")
            {
                var error = obj?["error"] as JsonObject;
                var data = error?["data"] as JsonObject;
                var detail = StringValue(data?["message"]) ?? StringValue(error?["message"]) ?? StringValue(obj?["message"]);
                return (null, string.IsNullOrWhiteSpace(detail) ? "error" : detail);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    private static string? StringValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

/// Runs Gemini CLI headless on the person's own Google login and streams the reply.
/// Headless runs keep no conversation here, so follow-ups carry the history in the prompt.
public sealed class GeminiRunner
{
    private Process? _process;
    private readonly List<(string Question, string Answer)> _history = new();

    /// npm puts gemini.cmd in %APPDATA%\npm on Windows; otherwise wherever Tools.Find looks.
    public static string? Binary => Tools.Find("gemini");

    /// An empty folder to run in, so Gemini never reads or indexes the home folder.
    private static string WorkFolder
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lumi", "gemini");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public void Reset()
    {
        Cancel();
        _history.Clear();
    }

    public void Cancel()
    {
        try { _process?.Kill(true); } catch { }
        _process = null;
    }

    public void Ask(string question, GeminiModel model, Action<Action> post, Action<string> onText, Action<string?> onDone, string? roleInstruction = null)
    {
        Cancel();
        var binary = Binary;
        if (binary == null)
        {
            onDone(S.ErrNoGemini);
            return;
        }

        // The conversation goes in on stdin, so no shell (gemini.cmd) parses it; -p adds the instructions after it.
        var input = new StringBuilder();
        foreach (var (q, a) in _history) input.Append($"User: {q}\n\nAssistant: {a}\n\n");
        input.Append(_history.Count == 0 ? question : "User: " + question);

        var psi = new ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = WorkFolder,
        };
        foreach (var a in new[] { "-p", RolePreset.AppendInstruction("Answer briefly, in the language of the question.", roleInstruction), "--output-format", "stream-json", "--approval-mode", "plan" })
            psi.ArgumentList.Add(a);
        if (model.Id != "") { psi.ArgumentList.Add("--model"); psi.ArgumentList.Add(model.Id); }

        Process p;
        try
        {
            p = Process.Start(psi)!;
        }
        catch (Exception e)
        {
            onDone(S.ErrGemini(e.Message));
            return;
        }
        _process = p;
        // Writing from a background task: gemini may exit at once (not signed in) and close the pipe,
        // and the prompt carries the whole conversation, so a synchronous write would block the UI.
        var payload = input.ToString();
        var stdin = p.StandardInput;
        Task.Run(() =>
        {
            try { stdin.Write(payload); stdin.Close(); }
            catch { /* the CLI is gone; its exit reports the failure */ }
        });
        p.ErrorDataReceived += (_, _) => { };
        p.BeginErrorReadLine();

        Task.Run(() =>
        {
            var reply = new StringBuilder();
            string? error = null;
            string? line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                JsonNode? obj;
                try { obj = JsonNode.Parse(line); } catch { continue; }
                switch ((string?)obj?["type"])
                {
                    case "message" when ((string?)obj?["role"] == "assistant"):
                        var piece = (string?)obj?["content"];
                        if (string.IsNullOrEmpty(piece)) break;
                        reply.Append(piece);
                        post(() => { if (_process != p) return; onText(piece); });
                        break;
                    case "error" when ((string?)obj?["severity"] == "error"):
                        error = (string?)obj?["message"];
                        break;
                    case "result" when ((string?)obj?["status"] == "error"):
                        error = (obj?["error"] is JsonObject e ? (string?)e["message"] : null) ?? error ?? "";
                        break;
                }
            }
            p.WaitForExit();
            var full = reply.ToString();
            post(() =>
            {
                if (_process != p) return; // cancelled or replaced
                _process = null;
                var text = error ?? "";
                if (new[] { "auth", "login", "credential", "sign in" }.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    onDone(S.ErrGeminiLogin);
                else if (error != null)
                    onDone(S.ErrGemini(error));
                else if (p.ExitCode != 0)
                    onDone(S.ErrGemini("exit " + p.ExitCode)); // killed or crashed mid-answer: no truncated reply in the history
                else if (full.Length == 0)
                    onDone(S.ErrEmpty("Gemini"));
                else
                {
                    _history.Add((question, full));
                    onDone(null);
                }
            });
        });
    }
}

/// Asks `claude auth status`, which answers from local credentials without a model call.
public static class ClaudeAuth
{
    public enum State { Checking, SignedIn, SignedOut, Missing }

    public static Task<State> CheckAsync() => Task.Run(() =>
    {
        if (ClaudeRunner.Binary == null) return State.Missing;
        Process? p = null;
        try
        {
            var psi = new ProcessStartInfo(ClaudeRunner.Binary, "auth status")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            p = Process.Start(psi)!;
            // Both pipes are read at once: the CLI writes progress to stderr, and a full pipe would hang it
            // before it could exit — and the 15 s wait would then never see the answer.
            var output = p.StandardOutput.ReadToEndAsync();
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            if (!p.WaitForExit(15000))
            {
                try { p.Kill(true); } catch { }
                try { output.Wait(TimeSpan.FromSeconds(2)); } catch { }
                return State.SignedOut;
            }
            return (bool?)JsonNode.Parse(output.GetAwaiter().GetResult())?["loggedIn"] == true ? State.SignedIn : State.SignedOut;
        }
        catch
        {
            return State.SignedOut;
        }
        finally
        {
            try { p?.Dispose(); } catch { }
        }
    });

    /// Opens a console on `claude auth login`.
    public static void SignIn()
    {
        if (ClaudeRunner.Binary == null) return;
        Tools.OpenTerminal(ClaudeRunner.Binary, "auth login");
    }
}

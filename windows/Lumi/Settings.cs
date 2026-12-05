using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace Lumi;

/// The Claude models the picker offers; Auto ("") leaves the choice to Claude Code's own default.
public sealed record ClaudeModel(string Id)
{
    public static readonly ClaudeModel[] All = { new(""), new("haiku"), new("sonnet"), new("opus"), new("fable") };

    public string Title => Id switch
    {
        "" => S.ModelAuto,
        _ => char.ToUpperInvariant(Id[0]) + Id.Substring(1),
    };

    public string Note => Id switch
    {
        "haiku" => S.NoteHaiku,
        "sonnet" => S.NoteSonnet,
        "opus" => S.NoteOpus,
        "fable" => S.NoteFable,
        _ => S.NoteAuto,
    };
}

/// Gemini models through the person's own Google login in Gemini CLI; "" leaves the choice to the CLI.
public sealed record GeminiModel(string Id, string Title)
{
    public static readonly GeminiModel[] All =
    {
        new("", "Gemini"),
        new("gemini-3.1-pro-preview", "Gemini 3.1 Pro"),
        new("gemini-3.8-flash", "Gemini 3.8 Flash"),
        new("gemini-3.1-flash-lite", "Gemini 3.1 Flash-Lite"),
    };

    public string Note => Id switch
    {
        "gemini-3.1-pro-preview" => S.NoteOpus,
        "gemini-3.8-flash" => S.NoteSonnet,
        "gemini-3.1-flash-lite" => S.NoteHaiku,
        _ => S.NoteGeminiAuto,
    };
}

/// A model on any OpenAI-compatible service. Windows uses DPAPI and Linux uses Secret Service.
public sealed class Connection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string ProtectedKey { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeyInSecretStore { get; set; }

    internal static bool TryGetApiBaseUri(string? address, out Uri uri)
    {
        if (Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var parsed) && parsed.Host.Length > 0
            && (parsed.Scheme == Uri.UriSchemeHttps
                || (parsed.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(parsed))))
        {
            uri = parsed;
            return true;
        }
        uri = null!;
        return false;
    }

    private static bool IsLoopbackHost(Uri uri) =>
        uri.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(uri.IdnHost, out var ip)
            && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip));

    private const string PlainPrefix = "plain:";
    private string? _transientKey;

    internal string? LegacyKey => ProtectedKey?.StartsWith(PlainPrefix, StringComparison.Ordinal) == true
        ? ProtectedKey[PlainPrefix.Length..] : null;

    [JsonIgnore]
    public string? Key
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return _transientKey ?? LegacyKey;
            if (string.IsNullOrEmpty(ProtectedKey)) return null;
            try
            {
                var bytes = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedKey), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch
            {
                return null;
            }
        }
        set
        {
            if (!OperatingSystem.IsWindows())
            {
                _transientKey = string.IsNullOrEmpty(value) ? null : value;
                ProtectedKey = "";
                return;
            }
            ProtectedKey = string.IsNullOrEmpty(value) ? "" :
                Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
        }
    }
}

/// Ready-made addresses for the add-connection form.
public sealed record ServicePreset(string Key, string BaseUrl, string Example, bool NeedsKey)
{
    public static readonly ServicePreset[] All =
    {
        new("OpenRouter", "https://openrouter.ai/api/v1", "openai/gpt-4o", true),
        new("OpenAI", "https://api.openai.com/v1", "gpt-4o", true),
        new("DeepSeek", "https://api.deepseek.com", "deepseek-flash", true),
        new("Groq", "https://api.groq.com/openai/v1", "llama-3.3-70b-versatile", true),
        new("Mistral", "https://api.mistral.ai/v1", "mistral-large-latest", true),
        new("YandexGPT", "https://ai.api.cloud.yandex.net/v1", "gpt://b1g…/yandexgpt", true),
        new("GigaChat", "https://api.giga.chat/v1", "GigaChat-2", true),
        new("ollama", "http://127.0.0.1:11434/v1", "llama3.2", false),
        new("lmstudio", "http://localhost:1234/v1", "", false),
        new("other", "", "", true),
    };

    public string Title => Key switch
    {
        "ollama" => S.PresetOllama,
        "lmstudio" => S.PresetLmstudio,
        "other" => S.PresetOther,
        _ => Key,
    };

    public string ModelHint => Key switch
    {
        "lmstudio" => S.HintLoadedModel,
        "other" => S.HintModelName,
        _ => S.HintExample(Example),
    };

    public override string ToString() => Title;
}

/// Choices kept across launches in %APPDATA%\Lumi\settings.json (~/.config/Lumi/settings.json on Linux).
public sealed class Settings
{
    public static Settings Shared { get; } = Load();

    /// "claude:<id>" or "custom:<guid>".
    public string Choice { get; set; } = "claude:";
    public List<Connection> Connections { get; set; } = new();
    public string RolePresetId { get; set; } = RolePreset.DefaultId;
    public List<RolePreset> RolePresets { get; set; } = new();

    internal IReadOnlyList<RolePreset> AvailableRoles()
    {
        var roles = new Dictionary<string, RolePreset>(StringComparer.OrdinalIgnoreCase);
        foreach (var role in RolePreset.BuiltIn()) roles.Add(role.Id, role);
        if (RolePresets != null)
        {
            foreach (var role in RolePresets)
            {
                if (role == null || string.IsNullOrWhiteSpace(role.Id) || string.IsNullOrWhiteSpace(role.Name) ||
                    string.IsNullOrWhiteSpace(role.Instruction)) continue;
                var id = role.Id.Trim();
                roles[id] = new RolePreset(id, role.Name.Trim(), role.Instruction.Trim());
            }
        }
        return roles.Values.ToArray();
    }

    internal RolePreset SelectedRole(IReadOnlyList<RolePreset>? roles = null)
    {
        roles ??= AvailableRoles();
        return roles.FirstOrDefault(role => string.Equals(role.Id, RolePresetId, StringComparison.OrdinalIgnoreCase))
            ?? roles[0];
    }

    internal void SelectRole(string id)
    {
        if (id == RolePresetId) return;
        var previous = RolePresetId;
        RolePresetId = id;
        try { WriteSettings(FilePath); }
        catch
        {
            RolePresetId = previous;
            throw;
        }
    }

    public bool ShowWelcomeOnLaunch { get; set; } = true;
    /// Whether results offer "Ask in ChatGPT" (opens chatgpt.com on the person's own login).
    public bool ShowChatGpt { get; set; } = true;
    /// Interface language code, "" for the system's.
    public string Language { get; set; } = "";
    /// The bar's shortcut as RegisterHotKey modifiers and virtual key; key 0 means the standard Alt + the key left of 1.
    public uint HotkeyModifiers { get; set; }
    public uint HotkeyKey { get; set; }
    /// Folders for "Ask my files" (experimental); none keeps it off.
    public List<string> LibraryFolders { get; set; } = new();
    /// The Ollama model that turns the files' pieces into vectors.
    public string LibraryEmbedModel { get; set; } = Library.DefaultEmbedModel;

    public event Action? Changed;

    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lumi");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    // Lumi used to be called ClaudeLight: bring its settings (and their encrypted keys) along once.
    private static Settings Load() => Load(FilePath,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClaudeLight", "settings.json"));

    internal static Settings Load(string filePath, string oldFile)
    {
        try
        {
            if (!File.Exists(filePath) && File.Exists(oldFile))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                File.Copy(oldFile, filePath);
            }
        }
        catch
        {
        }
        try
        {
            if (File.Exists(filePath))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(filePath));
                if (s != null)
                {
                    if (s.Choice.StartsWith("custom:") && s.Connection == null) s.Choice = "claude:";
                    return s;
                }
            }
        }
        catch
        {
            // A broken file starts over with defaults.
        }
        return new Settings();
    }

    public void Save() => SaveTo(FilePath);

    internal void SaveTo(string filePath)
    {
        WriteSettings(filePath);
        Changed?.Invoke();
    }

    private void WriteSettings(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        // Written next to the target, then moved over it in one step: a crash, a full disk or a killed
        // process leaves the old settings in place instead of a half-written file.
        var temp = filePath + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                // Legacy settings may still contain keys until Secret Service migration succeeds.
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                using var writer = new StreamWriter(stream);
                writer.Write(json);
            }
            File.Move(temp, filePath, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    [JsonIgnore]
    public Connection? Connection =>
        Choice.StartsWith("custom:") && Guid.TryParse(Choice.Substring(7), out var id)
            ? Connections.FirstOrDefault(c => c.Id == id)
            : null;

    [JsonIgnore]
    public ClaudeModel ClaudeModel =>
        System.Array.Find(ClaudeModel.All, m => "claude:" + m.Id == Choice) ?? ClaudeModel.All[0];

    [JsonIgnore]
    public string ChoiceTitle => Connection?.Name ?? GeminiModel?.Title ?? (IsCodex ? S.CodexTitle : IsOpenCode ? AnswerText.OpenCodeTitle : ClaudeModel.Title);

    /// "codex:" = ChatGPT through Codex CLI on the person's own login.
    [JsonIgnore]
    public bool IsCodex => Choice == "codex:";

    [JsonIgnore]
    public bool IsOpenCode => Choice == "opencode:";

    [JsonIgnore]
    internal bool UsesClaude => Connection == null && GeminiModel == null && !IsCodex && !IsOpenCode;

    /// The Gemini model when the choice is "gemini:<id>", else null.
    [JsonIgnore]
    public GeminiModel? GeminiModel =>
        Choice.StartsWith("gemini:") ? System.Array.Find(GeminiModel.All, m => "gemini:" + m.Id == Choice) ?? GeminiModel.All[0] : null;

    public void Select(string choice)
    {
        Choice = choice;
        Save();
    }

    public void Add(Connection c)
    {
        if (!Lumi.Connection.TryGetApiBaseUri(c.BaseUrl, out _))
            throw new ArgumentException(AnswerText.ApiAddressRequirement, nameof(c));
        var previousChoice = Choice;
        Connections.Add(c);
        Choice = "custom:" + c.Id;
        try { WriteSettings(FilePath); }
        catch
        {
            Connections.Remove(c);
            Choice = previousChoice;
            throw;
        }
        Changed?.Invoke();
    }

    public void Remove(Connection c)
    {
        Connections.RemoveAll(x => x.Id == c.Id);
        if (Choice == "custom:" + c.Id) Choice = "claude:";
        Save();
    }

    /// Moves a ClaudeLight start-with-Windows entry over to Lumi, once.
    public static void MigrateLaunchAtLogin()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue("ClaudeLight") != null) LaunchesAtLogin = true;
    }

    // Start with Windows: a value under the current user's Run key.
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // Start with Linux: a desktop entry in ~/.config/autostart.
    private static string AutostartFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "autostart", "lumi.desktop");

    /// The file to start: the AppImage itself when running from one, else this executable.
    public static string LaunchPath => Environment.GetEnvironmentVariable("APPIMAGE") ?? Environment.ProcessPath ?? "lumi";

    public static bool LaunchesAtLogin
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return File.Exists(AutostartFile);
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("Lumi") != null;
        }
        set
        {
            if (!OperatingSystem.IsWindows())
            {
                if (value)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(AutostartFile)!);
                    File.WriteAllText(AutostartFile, $"[Desktop Entry]\nType=Application\nName=Lumi\nExec=\"{LaunchPath}\" --startup\nX-GNOME-Autostart-enabled=true\n");
                }
                else
                {
                    File.Delete(AutostartFile);
                }
                return;
            }
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("Lumi", $"\"{Environment.ProcessPath}\" --startup");
            else key.DeleteValue("Lumi", false);
            key.DeleteValue("ClaudeLight", false);
        }
    }
}

/// Ollama's own API on this computer.
public static class Ollama
{
    /// Whether an address points at Ollama on this computer.
    public static bool IsOllama(string address) => address.Contains("localhost:11434") || address.Contains("127.0.0.1:11434");

    /// The installed models, or null when Ollama isn't running. 127.0.0.1 rather than localhost: Ollama listens on IPv4
    /// only, and Windows spends about two seconds on a refused IPv6 connection before it tries IPv4.
    public static async System.Threading.Tasks.Task<List<string>?> ModelsAsync()
    {
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var json = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("http://127.0.0.1:11434/api/tags"));
            var models = new List<string>();
            if (json.RootElement.TryGetProperty("models", out var list))
                foreach (var m in list.EnumerateArray())
                    if (m.TryGetProperty("name", out var name) && name.GetString() is { } n) models.Add(n);
            return models;
        }
        catch
        {
            return null;
        }
    }

    private static System.Net.Http.StringContent Json(System.Text.Json.Nodes.JsonObject body) =>
        new(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    /// Downloads a model, reporting progress from 0 to 1. Ollama keeps the finished parts, so a retry resumes.
    public static async System.Threading.Tasks.Task PullAsync(string model, Action<double> progress, System.Threading.CancellationToken cancel)
    {
        using var http = new System.Net.Http.HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, "http://127.0.0.1:11434/api/pull")
        {
            Content = Json(new() { ["model"] = model, ["stream"] = true }),
        };
        using var response = await http.SendAsync(request, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cancel);
        using var reader = new System.IO.StreamReader(await response.Content.ReadAsStreamAsync(cancel));
        var layers = new Dictionary<string, (double Total, double Done)>();
        while (true)
        {
            // A minute without a word means the download stalled: fail, and the next press resumes it.
            using var stall = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancel);
            stall.CancelAfter(TimeSpan.FromSeconds(60));
            var line = await reader.ReadLineAsync(stall.Token);
            if (line == null) throw new Exception("Ollama");
            if (line.Trim().Length == 0) continue;
            using var json = System.Text.Json.JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.TryGetProperty("error", out var error)) throw new Exception(error.GetString());
            if (root.TryGetProperty("digest", out var digest) && root.TryGetProperty("total", out var total) && total.GetDouble() > 0)
            {
                layers[digest.GetString() ?? ""] = (total.GetDouble(), root.TryGetProperty("completed", out var done) ? done.GetDouble() : 0);
                progress(layers.Values.Sum(l => l.Done) / layers.Values.Sum(l => l.Total));
            }
            if (root.TryGetProperty("status", out var status) && status.GetString() == "success") return;
        }
    }

    /// Builds one of Lumi's models on top of its downloaded base: the prompt, settings and sample dialogs.
    public static async System.Threading.Tasks.Task CreateAsync(LumiRecipe recipe, System.Threading.CancellationToken cancel)
    {
        var messages = new System.Text.Json.Nodes.JsonArray();
        foreach (var (question, answer) in LumiModels.Examples)
        {
            messages.Add(new System.Text.Json.Nodes.JsonObject { ["role"] = "user", ["content"] = question });
            messages.Add(new System.Text.Json.Nodes.JsonObject { ["role"] = "assistant", ["content"] = answer });
        }
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        using var response = await http.PostAsync("http://127.0.0.1:11434/api/create", Json(new()
        {
            ["model"] = recipe.Name, ["from"] = recipe.Base, ["system"] = LumiModels.SystemFor(OsName), ["messages"] = messages,
            ["parameters"] = new System.Text.Json.Nodes.JsonObject { ["temperature"] = recipe.Temperature, ["num_ctx"] = 8192 },
            ["stream"] = false,
        }), cancel);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        if (json.RootElement.TryGetProperty("error", out var error)) throw new Exception(error.GetString());
    }

    public static string OsName => OperatingSystem.IsWindows() ? "Windows" : "Linux";

    /// Lumi's models built by an older version don't know which system they run on; rebuilding one from the base
    /// already on disk takes seconds and downloads nothing. Models whose base is gone are left as they are.
    public static async System.Threading.Tasks.Task RefreshOwnModelsAsync()
    {
        try
        {
            var installed = await ModelsAsync();
            if (installed == null) return;
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            foreach (var recipe in LumiModels.All)
            {
                if (!IsInstalled(recipe, installed) || !installed.Contains(recipe.Base)) continue;
                using var response = await http.PostAsync("http://127.0.0.1:11434/api/show", Json(new() { ["model"] = recipe.Name }));
                using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var current = json.RootElement.TryGetProperty("system", out var s) ? s.GetString()?.Trim() : null;
                if (current != LumiModels.SystemFor(OsName)) await CreateAsync(recipe, default);
            }
        }
        catch
        {
            // Ollama is off or busy: try again next launch.
        }
    }

    /// This computer's memory, in whole gigabytes.
    public static int MemoryGB => (int)Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0);

    /// The largest of Lumi's models that fits this computer.
    public static LumiRecipe Recommended => LumiModels.All.LastOrDefault(r => r.MemoryGB <= MemoryGB) ?? LumiModels.All[0];

    public static bool IsInstalled(LumiRecipe recipe, List<string> models) =>
        models.Contains(recipe.Name) || models.Contains(recipe.Name + ":latest");
}

/// The GitHub bug form with the version, system and model filled in. Only names: no addresses or keys.
public static class BugReport
{
    public static string Url()
    {
        var version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "?";
        var model = Settings.Shared.ChoiceTitle;
        if (Settings.Shared.Connection is { } c) model += " / " + c.Model;
        return "https://github.com/AlbertS15/Lumi/issues/new?template=bug_report.yml"
            + "&version=" + Uri.EscapeDataString(version)
            + "&os=" + Uri.EscapeDataString(Platform())
            + "&model=" + Uri.EscapeDataString(model);
    }

    private static string Platform()
    {
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        if (!OperatingSystem.IsLinux())
            return System.Runtime.InteropServices.RuntimeInformation.OSDescription + ", " + arch;
        // The distro name and the desktop matter more on Linux than the kernel version (hotkeys, tray).
        var distro = "Linux";
        try
        {
            foreach (var line in File.ReadAllLines("/etc/os-release"))
                if (line.StartsWith("PRETTY_NAME=")) distro = line[12..].Trim('"');
        }
        catch { }
        var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "?";
        var session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") ?? "?";
        return $"{distro}, {desktop} ({session}), {arch}";
    }
}

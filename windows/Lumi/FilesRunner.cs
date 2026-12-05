using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Rag;

namespace Lumi;

/// Keeps the library in step with the settings: on start, on every change of folders and every 20 minutes.
public static class LibraryHost
{
    private static Timer? _timer;
    private static readonly RagPersistence Index = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumi", "library", "rag-index.bin"));
    internal static OllamaRagReranker Reranker { get; } = new(Index);
    private static readonly object RefreshGate = new();
    private static volatile string[] _folders = Array.Empty<string>();
    private static volatile RagSnapshot? _snapshot;
    private static volatile string? _refreshError;
    private static bool _started;
    private static bool _refreshPending;
    private static bool _refreshRunning;

    public static event Action? Changed;
    internal static event Action? FoldersRemoved;

    public static void Start()
    {
        Settings.Shared.Changed += Apply;
        Apply();
        _timer = new Timer(_ => RefreshInBackground(), null, TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(20));
    }

    private static void Apply()
    {
        var folders = Settings.Shared.LibraryFolders.Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(FolderPrefix).OfType<string>().Distinct(LibraryIndex.PathComparer).ToArray();
        if (_started && _folders.SequenceEqual(folders, LibraryIndex.PathComparer))
            return;

        var previous = _folders;
        _started = true;
        if (previous.Length == 0 && folders.Length > 0) _snapshot = null;
        _folders = folders;
        _refreshError = null;
        RefreshInBackground();
        if (previous.Except(folders, LibraryIndex.PathComparer).Any()) FoldersRemoved?.Invoke();
    }

    private static string? FolderPrefix(string folder)
    {
        try
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            return Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool Includes(string[] folders, string path) =>
        folders.Any(folder => path.StartsWith(folder,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    private static void RefreshInBackground()
    {
        lock (RefreshGate)
        {
            _refreshPending = true;
            if (_refreshRunning) return;
            _refreshRunning = true;
        }

        _ = Task.Run(() =>
        {
            while (true)
            {
                lock (RefreshGate)
                {
                    if (!_refreshPending)
                    {
                        _refreshRunning = false;
                        return;
                    }
                    _refreshPending = false;
                }

                var folders = _folders;
                try
                {
                    if (_snapshot == null && folders.Length > 0 &&
                        Index.LoadSnapshot(path => Includes(folders, path)) is { FileCount: > 0 } saved &&
                        ReferenceEquals(folders, _folders))
                    {
                        _snapshot = saved;
                        Changed?.Invoke();
                    }

                    var snapshot = Index.Refresh(folders);
                    if (ReferenceEquals(folders, _folders))
                    {
                        _snapshot = snapshot;
                        _refreshError = null;
                    }
                }
                catch (Exception e)
                {
                    if (ReferenceEquals(folders, _folders)) _refreshError = e.Message;
                }
                Changed?.Invoke();
            }
        });
    }

    internal static IReadOnlyList<RagHit>? SearchReadyIndex(string question)
    {
        var snapshot = _snapshot;
        var folders = _folders;
        return snapshot == null ? null : SearchFolders(snapshot.Index, question, folders);
    }

    internal static IReadOnlyList<RagHit> SearchFolders(RagIndex index, string question, string[] folderPrefixes)
    {
        var available = new Dictionary<string, bool>(LibraryIndex.PathComparer);
        return index.Search(question, 20, path =>
        {
            if (!available.TryGetValue(path, out var exists))
                available[path] = exists = Includes(folderPrefixes, path) && File.Exists(path);
            return exists;
        });
    }

    internal static bool IsCurrentSource(RagHit hit) =>
        Includes(_folders, hit.Chunk.Path) && File.Exists(hit.Chunk.Path);
    internal static string? RefreshError => _refreshError;
    internal static bool HasIndexedChunks => _snapshot is { ChunkCount: > 0 };

    public static bool IsEnabled => Settings.Shared.LibraryFolders.Count > 0;

    public static void AddFolders(IEnumerable<string> folders)
    {
        foreach (var f in folders)
            if (!string.IsNullOrWhiteSpace(f) && !Settings.Shared.LibraryFolders.Contains(f, LibraryIndex.PathComparer))
                Settings.Shared.LibraryFolders.Add(f);
        Settings.Shared.Save();
    }

    public static void RemoveFolder(string folder)
    {
        Settings.Shared.LibraryFolders.RemoveAll(f => LibraryIndex.PathComparer.Equals(f, folder));
        Settings.Shared.Save();
    }

    /// The folder with the home folder shortened to ~.
    public static string Short(string folder) =>
        folder.Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "~");

    public static string StatusText
    {
        get
        {
            if (!IsEnabled) return S.FilesStatusOff;
            if (_refreshError is { } error) return S.FilesStatusError(error);
            if (_snapshot is not { } snapshot) return AnswerText.FilesIndexPending;

            var counts = S.FilesStatusReady(snapshot.FileCount.ToString(), snapshot.ChunkCount.ToString());
            return snapshot.SkippedCount == 0 ? counts :
                counts + " · " + S.FilesStatusSkipped(snapshot.SkippedCount.ToString());
        }
    }

    /// Lumi's own models, the one recommended for this computer first, then the rest that fit, largest first.
    public static IEnumerable<string> PreferredChatModels =>
        new[] { Ollama.Recommended.Name }
            .Concat(LumiModels.All.Where(r => r.MemoryGB <= Ollama.MemoryGB).Reverse().Select(r => r.Name))
            .Concat(LumiModels.All.Select(r => r.Name))
            .Distinct();
}

/// Answers a question from the person's files with a model in the local Ollama, whatever model is chosen for chat.
public sealed class FilesRunner
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private CancellationTokenSource? _cts;

    public void Cancel()
    {
        _cts?.Cancel();
        _cts = null;
    }

    /// The callbacks run on the UI thread through `post`; onSources gets the files used and the model's name.
    public void Ask(string question, Action<Action> post, Action<IReadOnlyList<RagHit>, string> onSources,
        Action<string> onText, Action<string?> onDone, string? roleInstruction = null, string? context = null, bool selection = false)
    {
        Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;
        Task.Run(async () =>
        {
            // A callback from a request that was stopped or replaced must not touch the bar or the history.
            bool Current() => !cts.IsCancellationRequested && _cts == cts;
            void Post(Action a) => post(() => { if (Current()) a(); });
            try
            {
                if (context == null && !LibraryHost.IsEnabled)
                {
                    Post(() => onDone(S.FilesNoFolders));
                    return;
                }

                var hits = context == null
                    ? LibraryHost.SearchReadyIndex(question)
                    : RagContext.Find(question, context, selection);
                if (hits == null)
                {
                    Post(() => onDone(LibraryHost.RefreshError is { } error
                        ? S.FilesStatusError(error) : AnswerText.FilesIndexPending));
                    return;
                }
                if (hits.Count == 0)
                {
                    Post(() => onDone(context == null && LibraryHost.HasIndexedChunks ? S.FilesNoMatch : S.FilesEmpty));
                    return;
                }

                var models = await LocalOllama.ModelsAsync(token);
                if (models == null)
                {
                    Post(() => onDone(S.FilesStatusNoOllama));
                    return;
                }
                // The chosen chat model counts only when it's in this computer's Ollama.
                var chosen = Settings.Shared.Connection is { } c && Ollama.IsOllama(c.BaseUrl) ? c.Model : null;
                var model = LocalOllama.PickChatModel(models, chosen, LibraryHost.PreferredChatModels);
                if (model == null)
                {
                    Post(() => onDone(S.FilesNoChatModel));
                    return;
                }

                if (context == null && models.Any(item => !item.Remote && item.Is(OllamaRagReranker.DefaultModel)))
                    hits = await LibraryHost.Reranker.RerankAsync(question, hits, token);
                // A folder can be removed while Ollama is loading or reranking the candidates.
                if (context == null) hits = hits.Where(LibraryHost.IsCurrentSource).ToArray();
                hits = hits.Take(5).ToArray();
                if (hits.Count == 0)
                {
                    Post(() => onDone(S.FilesNoMatch));
                    return;
                }
                Post(() => onSources(hits, model));

                var prompt = RagPrompt.Build(question, hits);
                var systemPrompt = RolePreset.AppendInstruction(prompt.System, roleInstruction);
                if (!string.IsNullOrWhiteSpace(roleInstruction))
                    systemPrompt += "\n\nApply the role only when it is consistent with the file and grounding rules above.";
                var body = new JsonObject
                {
                    ["model"] = model,
                    ["messages"] = new JsonArray
                    {
                        new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                        new JsonObject { ["role"] = "user", ["content"] = prompt.User },
                    },
                    ["stream"] = true,
                    ["temperature"] = 0.2,
                    ["reasoning_effort"] = "none",
                };
                using var request = new HttpRequestMessage(HttpMethod.Post, LocalOllama.Host + "/v1/chat/completions")
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (!response.IsSuccessStatusCode)
                {
                    var detail = await response.Content.ReadAsStringAsync(token);
                    Post(() => onDone(S.FilesFailed($"{(int)response.StatusCode} {detail}")));
                    return;
                }
                using var stream = await response.Content.ReadAsStreamAsync(token);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var any = false;
                string? line;
                while ((line = await reader.ReadLineAsync(token)) != null)
                {
                    if (!line.StartsWith("data:")) continue;
                    var payload = line.Substring(5).Trim();
                    if (payload == "[DONE]") break;
                    JsonNode? obj;
                    try { obj = JsonNode.Parse(payload); } catch { continue; }
                    var piece = (string?)obj?["choices"]?[0]?["delta"]?["content"];
                    if (string.IsNullOrEmpty(piece)) continue;
                    any = true;
                    Post(() => onText(piece));
                }
                Post(() => onDone(any ? null : S.ErrEmpty(model)));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                Post(() => onDone(S.FilesFailed(e.Message)));
            }
        });
    }
}

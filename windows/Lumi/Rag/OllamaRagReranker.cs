using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Lumi.Rag;

public sealed class OllamaRagReranker : IRagReranker
{
    public const string DefaultModel = "nomic-embed-text";

    private static readonly HttpClient LocalHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
    });
    private readonly RagPersistence _cache;
    private readonly Func<string[], CancellationToken, Task<float[][]>> _embed;
    private readonly string _model;

    public OllamaRagReranker(RagPersistence cache, string model = DefaultModel)
        : this(cache, LocalHttp, model) { }

    internal OllamaRagReranker(RagPersistence cache, HttpClient http, string model = DefaultModel)
        : this(cache, (input, token) => EmbedAsync(http, model, input, token), model) { }

    internal OllamaRagReranker(RagPersistence cache,
        Func<string[], CancellationToken, Task<float[][]>> embed, string model = DefaultModel)
    {
        _cache = cache;
        _embed = embed;
        _model = model;
    }

    public async Task<IReadOnlyList<RagHit>> RerankAsync(
        string query, IReadOnlyList<RagHit> candidates, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (candidates.Count == 0)
            return candidates;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMilliseconds(900));
        try
        {
            var vectors = candidates.Select(hit => _cache.GetEmbedding(_model, hit.Chunk)).ToArray();
            var missing = Enumerable.Range(0, vectors.Length).Where(i => vectors[i] == null).ToArray();
            var input = new[] { LocalOllama.Prefix(_model, true, null) + query }
                .Concat(missing.Select(i => LocalOllama.Prefix(_model, false, null) + candidates[i].Chunk.Text))
                .ToArray();
            var embedded = await _embed(input, budget.Token).WaitAsync(budget.Token).ConfigureAwait(false);
            if (embedded.Length != input.Length || embedded[0] is not { Length: > 0 } queryVector ||
                !embedded.All(v => Valid(v, queryVector.Length)))
                return candidates;

            var additions = new Dictionary<RagChunk, float[]>();
            for (var i = 0; i < missing.Length; i++)
            {
                var index = missing[i];
                vectors[index] = embedded[i + 1];
                additions[candidates[index].Chunk] = embedded[i + 1];
            }

            if (!vectors.All(v => Valid(v, queryVector.Length)))
                return candidates;

            if (additions.Count > 0)
            {
                try { _cache.SaveEmbeddings(_model, additions, budget.Token); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }

            return candidates.Select((hit, i) => (Hit: hit, Similarity: Ranking.Cosine(queryVector, vectors[i]!)))
                .OrderByDescending(item => item.Similarity).Select(item => item.Hit).ToArray();
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested &&
            e is HttpRequestException or OperationCanceledException or IOException or JsonException or InvalidOperationException or
                KeyNotFoundException or FormatException)
        {
            return candidates;
        }
    }

    private static bool Valid(float[]? vector, int length) =>
        vector != null && vector.Length == length && vector.All(float.IsFinite) && vector.Any(value => value != 0);

    private static async Task<float[][]> EmbedAsync(HttpClient http, string model, string[] input, CancellationToken token)
    {
        using var response = await http.PostAsJsonAsync(LocalOllama.Host + "/api/embed",
            new { model, input, truncate = true }, token).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            return json.RootElement.GetProperty("embeddings").EnumerateArray().Select(ReadVector).ToArray();
        }

        // Old servers return a plain 404. Ollama returns a JSON error when the model itself is missing.
        if (response.StatusCode != HttpStatusCode.MethodNotAllowed &&
            (response.StatusCode != HttpStatusCode.NotFound ||
             (await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)).TrimStart().StartsWith('{')))
            response.EnsureSuccessStatusCode();

        return await Task.WhenAll(input.Select(async prompt =>
        {
            using var legacy = await http.PostAsJsonAsync(LocalOllama.Host + "/api/embeddings",
                new { model, prompt }, token).ConfigureAwait(false);
            legacy.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await legacy.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            return ReadVector(json.RootElement.GetProperty("embedding"));
        })).ConfigureAwait(false);
    }

    private static float[] ReadVector(JsonElement value) =>
        value.EnumerateArray().Select(number => number.GetSingle()).ToArray();
}

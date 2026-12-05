using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Lumi.Rag;

public sealed record RagHit(RagChunk Chunk, double Score);

public interface IRagReranker
{
    /// Returns the supplied candidates in relevance order, optionally dropping candidates.
    /// Score on each hit is the original BM25 score.
    Task<IReadOnlyList<RagHit>> RerankAsync(
        string query, IReadOnlyList<RagHit> candidates, CancellationToken cancellationToken);
}

public sealed class RagIndex
{
    private const double K1 = 1.2;
    private const double B = 0.75;
    private static readonly Regex Tokens = new(@"[\p{L}\p{Nd}]+", RegexOptions.Compiled);
    private readonly Dictionary<string, List<Posting>> _postings = new(StringComparer.Ordinal);
    private readonly (RagChunk Chunk, int Length)[] _documents;
    private readonly double _averageLength;
    private readonly record struct Posting(int Document, int Frequency);

    public RagIndex(IEnumerable<RagChunk> chunks)
    {
        var documents = new List<(RagChunk, int)>();
        foreach (var chunk in chunks)
        {
            var tokens = Tokenize(chunk.Text);
            if (tokens.Length == 0)
                continue;

            foreach (var term in tokens.GroupBy(token => token, StringComparer.Ordinal))
            {
                if (!_postings.TryGetValue(term.Key, out var postings))
                    _postings[term.Key] = postings = new List<Posting>();
                postings.Add(new Posting(documents.Count, term.Count()));
            }
            documents.Add((chunk, tokens.Length));
        }
        _documents = documents.ToArray();
        _averageLength = _documents.Select(document => (double)document.Length).DefaultIfEmpty().Average();
    }

    public static string[] Tokenize(string text) =>
        Tokens.Matches(text.Normalize(NormalizationForm.FormC).ToLowerInvariant())
            .Select(match => match.Value).ToArray();

    public IReadOnlyList<RagHit> Search(string query, int limit = 5, Func<string, bool>? includesPath = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        if (limit == 0)
            return Array.Empty<RagHit>();

        var scores = new Dictionary<int, double>();
        foreach (var token in Tokenize(query).Distinct(StringComparer.Ordinal))
        {
            if (!_postings.TryGetValue(token, out var postings))
                continue;

            var idf = Math.Log(1 + (_documents.Length - postings.Count + 0.5) / (postings.Count + 0.5));
            foreach (var posting in postings)
            {
                var length = _documents[posting.Document].Length;
                var normalization = K1 * (1 - B + B * length / _averageLength);
                scores[posting.Document] = scores.GetValueOrDefault(posting.Document) +
                    idf * posting.Frequency * (K1 + 1) / (posting.Frequency + normalization);
            }
        }

        return scores.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key)
            .Where(pair => includesPath == null || includesPath(_documents[pair.Key].Chunk.Path))
            .Take(limit).Select(pair => new RagHit(_documents[pair.Key].Chunk, pair.Value)).ToArray();
    }

    public async Task<IReadOnlyList<RagHit>> SearchAsync(
        string query, int limit = 5, IRagReranker? reranker = null, int candidateLimit = 20,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(candidateLimit);
        cancellationToken.ThrowIfCancellationRequested();
        if (reranker == null || limit == 0)
            return Search(query, limit);

        var candidates = Search(query, Math.Max(limit, candidateLimit));
        if (candidates.Count == 0)
            return candidates;

        var reranked = await reranker.RerankAsync(query, candidates, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return reranked.Take(limit).ToArray();
    }
}

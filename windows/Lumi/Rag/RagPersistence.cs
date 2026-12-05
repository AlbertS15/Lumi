using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Lumi.Rag;

public sealed record RagSnapshot(RagIndex Index, int FileCount, int ChunkCount, int SkippedCount);

/// Stores source chunks and file stamps. BM25 postings are built in memory from the saved chunks.
public sealed class RagPersistence(string indexPath)
{
    internal const int FormatVersion = 2;

    private sealed record FileEntry(DateTime LastWriteTimeUtc, long Size, RagChunk[] Chunks,
        string? Model = null, Dictionary<int, float[]>? Embeddings = null);
    private sealed record IndexFile(int Version, Dictionary<string, FileEntry> Files);

    private readonly string _indexPath = Path.GetFullPath(indexPath);
    private readonly object _gate = new();
    private Dictionary<string, FileEntry>? _files;
    private RagSnapshot? _snapshot;
    private bool _needsSave;

    internal RagSnapshot? LoadSnapshot(Func<string, bool> includesPath)
    {
        lock (_gate)
        {
            _files ??= Load();
            if (_files == null) return null;
            var included = _files.Where(pair => includesPath(pair.Key)).Select(pair => pair.Value).ToArray();
            return BuildSnapshot(included, included.Count(file => file.Chunks.Length == 0));
        }
    }

    public RagSnapshot Refresh(IEnumerable<string> folders, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_files == null)
            {
                _files = Load();
                _needsSave = _files == null;
                _files ??= new Dictionary<string, FileEntry>(LibraryIndex.PathComparer);
            }
            var next = new Dictionary<string, FileEntry>(LibraryIndex.PathComparer);
            var seen = new HashSet<string>(LibraryIndex.PathComparer);
            var skipped = 0;
            var changed = false;
            foreach (var folder in folders)
            {
                string[] paths;
                try { paths = RagChunker.EnumerateFiles(folder); }
                catch (DirectoryNotFoundException) { continue; }
                catch (UnauthorizedAccessException) { continue; }

                foreach (var path in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (next.Count >= Library.MaxFiles)
                        break;
                    if ((!RagChunker.IsPlainText(path) && !DocText.Supported(path)) || !seen.Add(path))
                        continue;

                    try
                    {
                        var info = new FileInfo(path);
                        var size = info.Length;
                        var modified = info.LastWriteTimeUtc;
                        if (_files.TryGetValue(path, out var saved) &&
                            saved.Size == size && saved.LastWriteTimeUtc == modified)
                        {
                            next.Add(path, saved);
                            continue;
                        }

                        var chunks = size > DocText.MaxBytes ? Array.Empty<RagChunk>() :
                            RagChunker.Split(path, DocText.Read(path)).Take(Library.MaxChunksPerFile).ToArray();
                        info.Refresh();
                        if (!info.Exists || info.Length != size || info.LastWriteTimeUtc != modified)
                        {
                            skipped++;
                            continue;
                        }

                        next.Add(path, new FileEntry(modified, size, chunks));
                        changed = true;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or
                        System.Xml.XmlException or UglyToad.PdfPig.Core.PdfDocumentFormatException or
                        UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException)
                    {
                        // A file that could not be read is retried on the next refresh.
                        skipped++;
                    }
                }
            }

            changed |= next.Count != _files.Count;
            cancellationToken.ThrowIfCancellationRequested();
            skipped += next.Values.Count(file => file.Chunks.Length == 0);
            if (!changed && _snapshot is { } current)
                return _snapshot = current with { SkippedCount = skipped };

            var snapshot = BuildSnapshot(next.Values, skipped);
            cancellationToken.ThrowIfCancellationRequested();
            if (changed || _needsSave)
                Save(next);
            _needsSave = false;
            _files = next;
            return _snapshot = snapshot;
        }
    }

    private static RagSnapshot BuildSnapshot(IEnumerable<FileEntry> files, int skipped)
    {
        var indexed = files.Where(file => file.Chunks.Length > 0).ToArray();
        var chunks = indexed.OrderBy(file => file.Chunks[0].Path, StringComparer.Ordinal)
            .SelectMany(file => file.Chunks).ToArray();
        return new RagSnapshot(new RagIndex(chunks), indexed.Length, chunks.Length, skipped);
    }

    internal float[]? GetEmbedding(string model, RagChunk chunk)
    {
        // A refresh owns this lock for the entire scan. Treat a busy cache as a miss.
        if (!Monitor.TryEnter(_gate)) return null;
        try
        {
            if (_files == null || !_files.TryGetValue(chunk.Path, out var file) ||
                file.Model != model || file.Embeddings == null)
                return null;

            return file.Embeddings.GetValueOrDefault(Array.IndexOf(file.Chunks, chunk));
        }
        finally { Monitor.Exit(_gate); }
    }

    internal void SaveEmbeddings(string model, IReadOnlyDictionary<RagChunk, float[]> embeddings,
        CancellationToken cancellationToken)
    {
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (_files == null)
                return;

            var next = new Dictionary<string, FileEntry>(_files, LibraryIndex.PathComparer);
            var changed = false;
            foreach (var group in embeddings.GroupBy(pair => pair.Key.Path, LibraryIndex.PathComparer))
            {
                if (!_files.TryGetValue(group.Key, out var file))
                    continue;

                var vectors = file.Model == model && file.Embeddings != null
                    ? new Dictionary<int, float[]>(file.Embeddings) : new Dictionary<int, float[]>();
                foreach (var (chunk, vector) in group)
                {
                    var index = Array.IndexOf(file.Chunks, chunk);
                    if (index < 0)
                        continue;

                    vectors[index] = vector;
                    next[group.Key] = file with { Model = model, Embeddings = vectors };
                    changed = true;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!changed)
                return;

            Save(next);
            _files = next;
        }
        finally { Monitor.Exit(_gate); }
    }

    private Dictionary<string, FileEntry>? Load()
    {
        try
        {
            using var file = File.OpenRead(_indexPath);
            var saved = JsonSerializer.Deserialize<IndexFile>(file);
            if (saved is { Version: FormatVersion, Files: not null } &&
                saved.Files.All(pair => pair.Value is { Size: >= 0, Chunks: not null } &&
                    pair.Value.Chunks.All(chunk => chunk is { StartLine: > 0, Text: not null } &&
                        chunk.EndLine >= chunk.StartLine && chunk.Path == pair.Key)))
                return new Dictionary<string, FileEntry>(saved.Files, LibraryIndex.PathComparer);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException or ArgumentException)
        {
        }

        return null;
    }

    private void Save(Dictionary<string, FileEntry> files)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_indexPath)!);
        var temporary = _indexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(stream, new IndexFile(FormatVersion, files));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _indexPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

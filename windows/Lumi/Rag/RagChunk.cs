using System;
using System.Collections.Generic;
using System.IO;

namespace Lumi.Rag;

public sealed record RagChunk(string Path, int StartLine, int EndLine, string Text);

public static class RagChunker
{
    public static IEnumerable<RagChunk> Scan(
        string directory, int size = 1200, int overlap = 200)
    {
        ValidateWindow(size, overlap);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        var paths = Directory.GetFiles(Path.GetFullPath(directory), "*", options);
        Array.Sort(paths, StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (Path.GetExtension(path).ToLowerInvariant() is not (".md" or ".txt" or ".cs" or ".swift" or ".py" or ".json"))
                continue;
            if (new FileInfo(path).Length > DocText.MaxBytes)
                continue;

            foreach (var chunk in Split(path, DocText.PlainText(File.ReadAllBytes(path)), size, overlap))
                yield return chunk;
        }
    }

    /// Splits by UTF-16 character budget. Line ranges are one-based and inclusive.
    public static IEnumerable<RagChunk> Split(string path, string text, int size = 1200, int overlap = 200)
    {
        ValidateWindow(size, overlap);
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n')
                lineStarts.Add(i + 1);

        var start = 0;
        while (start < text.Length)
        {
            var end = start + Math.Min(size, text.Length - start);
            if (end < text.Length)
            {
                // Prefer a line break in the latter half of the window.
                var newline = text.LastIndexOf('\n', end - 1, size / 2);
                if (newline >= 0)
                    end = newline + 1;
                else if (char.IsLowSurrogate(text[end]) && char.IsHighSurrogate(text[end - 1]))
                    end--;
            }

            var piece = text[start..end];
            if (!string.IsNullOrWhiteSpace(piece))
                yield return new RagChunk(path, LineAt(lineStarts, start), LineAt(lineStarts, end - 1), piece);

            if (end == text.Length)
                break;
            start = end - overlap;
            if (char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1]))
                start--;
        }
    }

    private static int LineAt(List<int> lineStarts, int offset)
    {
        var index = lineStarts.BinarySearch(offset);
        return index >= 0 ? index + 1 : ~index;
    }

    private static void ValidateWindow(int size, int overlap)
    {
        if (size < 4)
            throw new ArgumentOutOfRangeException(nameof(size));
        if (overlap < 0 || overlap >= size / 2)
            throw new ArgumentOutOfRangeException(nameof(overlap));
    }
}

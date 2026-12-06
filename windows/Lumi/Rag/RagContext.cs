using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Lumi.Rag;

internal static class RagContext
{
    internal const string ClipboardSource = "clipboard";
    internal const string SelectionSource = "selection";

    internal static IReadOnlyList<RagHit> Find(string question, string context, bool selection)
    {
        IEnumerable<RagChunk> chunks;
        var path = context.Trim().Trim('"');
        if (!selection && File.Exists(path))
            chunks = ReadFile(Path.GetFullPath(path));
        else if (!selection && Directory.Exists(path))
            chunks = RagChunker.EnumerateFiles(path).Where(Supported).Take(100).SelectMany(ReadFile);
        else
            chunks = RagChunker.Split(selection ? SelectionSource : ClipboardSource, context);

        var excerpts = chunks.Take(200).ToArray();
        var ranked = new RagIndex(excerpts).Search(question);
        return ranked.Count > 0 ? ranked : excerpts.Take(5).Select(chunk => new RagHit(chunk, 0)).ToArray();
    }

    private static bool Supported(string path) => RagChunker.IsPlainText(path) || DocText.Supported(path);

    private static IEnumerable<RagChunk> ReadFile(string path)
    {
        try
        {
            if (Supported(path) && new FileInfo(path).Length <= DocText.MaxBytes)
                return RagChunker.Split(path, DocText.Read(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or
            System.Xml.XmlException or UglyToad.PdfPig.Core.PdfDocumentFormatException or
            UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException) { }
        return Array.Empty<RagChunk>();
    }

    internal static bool IsFile(RagChunk chunk) => Path.IsPathFullyQualified(chunk.Path) && Supported(chunk.Path);

    internal static void Open(RagChunk chunk)
    {
        if (!IsFile(chunk) || !File.Exists(chunk.Path))
            return;

        if (RagChunker.IsPlainText(chunk.Path) || Path.GetExtension(chunk.Path).Equals(".markdown", StringComparison.OrdinalIgnoreCase))
        {
            string target = FormattableString.Invariant($"{chunk.Path}:{chunk.StartLine}");
            var commands = OperatingSystem.IsWindows()
                ? new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Microsoft VS Code", "Code.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft VS Code", "Code.exe"),
                    "Code.exe",
                }
                : new[] { "code", "code-oss", "codium" };

            foreach (var command in commands)
            {
                if (TryStart(new ProcessStartInfo(command) { ArgumentList = { "--goto", target }, UseShellExecute = false }))
                    return;
            }

            if (OperatingSystem.IsWindows())
            {
                if (!TryStart(new ProcessStartInfo(chunk.Path) { Verb = "edit", UseShellExecute = true }))
                    TryStart(new ProcessStartInfo("notepad.exe") { ArgumentList = { chunk.Path }, UseShellExecute = false });
                return;
            }
        }

        if (OperatingSystem.IsWindows())
            TryStart(new ProcessStartInfo(chunk.Path) { UseShellExecute = true });
        else
            TryStart(new ProcessStartInfo("xdg-open") { ArgumentList = { chunk.Path }, UseShellExecute = false });
    }

    // Only citations independently supplied by retrieval are eligible to open files.
    internal static RagChunk? CitationAt(string text, int offset, IEnumerable<RagHit> sources)
    {
        if (offset < 0 || offset >= text.Length)
            return null;

        var start = text.LastIndexOf('[', offset);
        if (start < 0)
            return null;

        foreach (var source in sources)
        {
            var citation = RagPrompt.Citation(source.Chunk);
            var position = start;
            while (position >= 0 && offset - position < citation.Length)
            {
                if (IsFile(source.Chunk) && text.AsSpan(position).StartsWith(citation, StringComparison.Ordinal))
                    return source.Chunk;
                position = position == 0 ? -1 : text.LastIndexOf('[', position - 1);
            }
        }
        return null;
    }

    private static bool TryStart(ProcessStartInfo info)
    {
        try
        {
            using var process = Process.Start(info);
            return true;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}

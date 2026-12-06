using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Lumi;

public sealed record Hit(string Name, string Path, bool IsApp)
{
    public string Subtitle =>
        IsApp ? S.Application : (System.IO.Path.GetDirectoryName(Path) ?? "")
            .Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "~");
}

/// Start-menu shortcuts for apps, and the Windows Search index for files (what Explorer's search box reads).
public sealed class FileSearch
{
    private readonly List<Hit> _apps = new();
    private volatile int _appsReady; // 0 — loading, 1 — ready
    private CancellationTokenSource? _cts;

    public FileSearch() => Task.Run(() =>
    {
        var apps = LoadApps();
        lock (_apps) { _apps.Clear(); _apps.AddRange(apps); }
        _appsReady = 1;
    });

    private static List<Hit> LoadApps()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
        };
        var apps = new Dictionary<string, Hit>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Where(Directory.Exists))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    var name = System.IO.Path.GetFileNameWithoutExtension(file);
                    if (name.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                    apps.TryAdd(name, new Hit(name, file, true));
                }
            }
            catch
            {
                // An unreadable folder is skipped.
            }
        }
        return apps.Values.ToList();
    }

    /// Debounced search; `onResults` runs on a background thread with the newest results only.
    public void Search(string text, Action<List<Hit>> onResults)
    {
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var term = text.Trim();
        if (term.Length == 0)
        {
            onResults(new List<Hit>());
            return;
        }

        Task.Run(async () =>
        {
            await Task.Delay(120, cts.Token);
            // In the first ~300 ms after launch the app list is still warming up: wait for it briefly.
            if (_appsReady == 0)
                for (var i = 0; i < 15 && _appsReady == 0 && !cts.IsCancellationRequested; i++)
                    await Task.Delay(20);
            List<Hit> snapshot;
            lock (_apps) snapshot = _apps.ToList();
            var apps = MatchApps(snapshot, term);
            if (!cts.IsCancellationRequested) onResults(apps);

            var files = QueryIndex(term, cts.Token);
            if (cts.IsCancellationRequested) return;
            onResults(Merge(apps, files, term));
        }, cts.Token);
    }

    /// Apps whose name contains the text: those starting with it first, then shorter names, at most five.
    internal static List<Hit> MatchApps(IEnumerable<Hit> apps, string term) => apps
        .Where(a => a.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
        .OrderBy(a => a.Name.StartsWith(term, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
        .ThenBy(a => a.Name.Length)
        .Take(5)
        .ToList();

    /// Apps, then files named like the text, then files that only match inside: twelve rows in all.
    internal static List<Hit> Merge(List<Hit> apps, List<Hit> files, string term)
    {
        var named = files.Where(f => f.Name.Contains(term, StringComparison.OrdinalIgnoreCase));
        var rest = files.Where(f => !f.Name.Contains(term, StringComparison.OrdinalIgnoreCase));
        return apps.Concat(named.Concat(rest).Take(12 - apps.Count)).ToList();
    }

    private static List<Hit> QueryIndex(string term, CancellationToken token)
    {
        var hits = new List<Hit>();
        var like = term.Replace("'", "''").Replace("%", "[%]").Replace("_", "[_]");
        var contains = new string(term.Where(ch => ch != '"' && ch != '\'').ToArray());
        var sql =
            "SELECT TOP 60 System.ItemPathDisplay, System.ItemNameDisplay FROM SystemIndex " +
            $"WHERE SCOPE='file:' AND (System.ItemNameDisplay LIKE '%{like}%'" +
            (contains.Length > 0 ? $" OR CONTAINS(*, '\"{contains}*\"')" : "") +
            ") ORDER BY System.DateAccessed DESC";
        try
        {
            using var connection = new OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';");
            connection.Open();
            using var command = new OleDbCommand(sql, connection);
            using var reader = command.ExecuteReader();
            while (reader.Read() && !token.IsCancellationRequested)
            {
                var path = reader.IsDBNull(0) ? null : reader.GetString(0);
                if (path == null || IsNoise(path)) continue;
                var name = reader.IsDBNull(1) ? System.IO.Path.GetFileName(path) : reader.GetString(1);
                hits.Add(new Hit(name, path, false));
            }
        }
        catch
        {
            // Windows Search off or unavailable: apps still show.
        }
        return hits;
    }

    internal static bool IsNoise(string path)
    {
        var blocked = new[] { @"\AppData\", @"\Windows\", @"\ProgramData\", @"\$Recycle.Bin\", @"\node_modules\", @"\.git\" };
        return blocked.Any(b => path.Contains(b, StringComparison.OrdinalIgnoreCase));
    }
}

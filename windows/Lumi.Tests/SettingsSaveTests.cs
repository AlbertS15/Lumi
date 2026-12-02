using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace Lumi.Tests;

/// Tests for the atomic settings write (Wave 1.1): temp file + chmod before any byte + File.Move.
/// Runners for the network code are covered separately; this file never touches Settings.Shared.
public class SettingsSaveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lumi-tests-" + Guid.NewGuid().ToString("N"));

    public SettingsSaveTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private string Target => Path.Combine(_dir, "settings.json");

    private void Save(Settings s) =>
        typeof(Settings).GetMethod("SaveTo", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(s, new object[] { Target });

    [Fact]
    public void SaveLeavesAValidFileAndNoTemp()
    {
        var s = new Settings { Language = "ru", ShowChatGpt = false };
        Save(s);

        Assert.True(File.Exists(Target));
        // The written file parses back into an equal object.
        var back = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Target));
        Assert.NotNull(back);
        Assert.Equal("ru", back!.Language);
        Assert.False(back.ShowChatGpt);
        // No temp file may survive, success or failure.
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void SaveOverwritesTheExistingFile()
    {
        File.WriteAllText(Target, "sentinel");
        Save(new Settings { Language = "de" });

        Assert.DoesNotContain("sentinel", File.ReadAllText(Target));
        var back = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Target));
        Assert.Equal("de", back!.Language);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void SaveKeepsTheOwnerOnlyModeOnUnix()
    {
        if (OperatingSystem.IsWindows()) return; // DPAPI user scope instead of file mode.

        Save(new Settings());
        var mode = File.GetUnixFileMode(Target);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
    }

    [Fact]
    public void FailedSaveDoesNotDestroyTheOldFile()
    {
        File.WriteAllText(Target, "old-good-content");
        // A target whose directory part is a *file*: CreateDirectory throws, the old file must live.
        var blocked = Path.Combine(Target, "settings.json");
        var s = new Settings();
        Assert.ThrowsAny<Exception>(() =>
            typeof(Settings).GetMethod("SaveTo", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(s, new object[] { blocked }));

        Assert.Equal("old-good-content", File.ReadAllText(Target));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }
}

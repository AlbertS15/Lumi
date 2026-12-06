using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace Lumi.Tests;

public sealed class LinuxSecretsTests
{
    [Fact]
    public async Task Migration_writes_the_secret_before_removing_the_legacy_value()
    {
        var connection = new Connection { ProtectedKey = "plain:old-key" };
        var folder = TestEnv.TempDir();
        var path = Path.Combine(folder, "settings.json");
        var settings = new Settings { Connections = { connection }, Choice = "custom:" + connection.Id };
        settings.SaveTo(path);
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var migration = LinuxSecrets.MigrateAsync(connection, () => settings.SaveTo(path),
            (id, key) =>
            {
                Assert.Equal(connection.Id, id);
                Assert.Equal("old-key", key);
                return stored.Task;
            });

        Assert.Equal("plain:old-key", connection.ProtectedKey);
        Assert.Contains("plain:old-key", File.ReadAllText(path));
        stored.SetResult();
        await migration;

        Assert.Equal("", connection.ProtectedKey);
        Assert.True(connection.KeyInSecretStore);
        Assert.DoesNotContain("old-key", File.ReadAllText(path));
        var reloaded = Assert.IsType<Connection>(Settings.Load(path, Path.Combine(folder, "legacy.json")).Connection);
        Assert.Equal(connection.Id, reloaded.Id);
        Assert.True(reloaded.KeyInSecretStore);
        Assert.Null(reloaded.Key);
    }

    [Fact]
    public async Task Migration_preserves_the_legacy_value_when_the_keyring_is_unavailable()
    {
        var connection = new Connection { ProtectedKey = "plain:old-key" };
        var saved = false;
        await Assert.ThrowsAsync<LinuxSecrets.UnavailableException>(() =>
            LinuxSecrets.MigrateAsync(connection, () => saved = true,
                (_, _) => Task.FromException(new LinuxSecrets.UnavailableException())));

        Assert.False(saved);
        Assert.False(connection.KeyInSecretStore);
        Assert.Equal("plain:old-key", connection.ProtectedKey);
    }

    [Fact]
    public async Task Migration_keeps_the_legacy_value_if_settings_cannot_be_saved()
    {
        var connection = new Connection { ProtectedKey = "plain:old-key" };
        await Assert.ThrowsAsync<IOException>(() =>
            LinuxSecrets.MigrateAsync(connection, () => throw new IOException(), (_, _) => Task.CompletedTask));

        Assert.False(connection.KeyInSecretStore);
        Assert.Equal("plain:old-key", connection.ProtectedKey);
    }
}

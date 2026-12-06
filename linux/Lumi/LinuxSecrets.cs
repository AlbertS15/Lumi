using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Lumi;

internal static class LinuxSecrets
{
    internal static string Unavailable => AnswerText.Localize(
        "The system keyring is unavailable. Unlock it and check that Secret Service and secret-tool are installed.",
        "Системное хранилище ключей недоступно. Разблокируйте его и проверьте, что установлены Secret Service и secret-tool.",
        "Der System-Schlüsselbund ist nicht verfügbar. Entsperre ihn und prüfe, ob Secret Service und secret-tool installiert sind.",
        "El llavero del sistema no está disponible. Desbloquéalo y comprueba que Secret Service y secret-tool estén instalados.",
        "Le trousseau système est indisponible. Déverrouillez-le et vérifiez que Secret Service et secret-tool sont installés.");

    internal sealed class UnavailableException() : Exception(Unavailable);

    internal static string SettingsError => AnswerText.Localize(
        "Could not save the connection settings.", "Не удалось сохранить настройки подключения.",
        "Die Verbindungseinstellungen konnten nicht gespeichert werden.",
        "No se pudo guardar la configuración de la conexión.",
        "Impossible d’enregistrer les paramètres de connexion.");

    internal static async Task StoreAsync(Guid id, string key) =>
        _ = await RunAsync("store", id, key, CancellationToken.None);

    internal static Task<string> LookupAsync(Guid id, CancellationToken cancellationToken) =>
        RunAsync("lookup", id, null, cancellationToken);

    internal static async Task ClearAsync(Guid id) =>
        _ = await RunAsync("clear", id, null, CancellationToken.None);

    internal static async Task MigrateAsync(Connection connection, Action save, Func<Guid, string, Task> store)
    {
        if (connection.LegacyKey is not { Length: > 0 } key) return;
        var oldValue = connection.ProtectedKey;
        var oldMarker = connection.KeyInSecretStore;
        await store(connection.Id, key);
        connection.KeyInSecretStore = true;
        connection.ProtectedKey = "";
        try { save(); }
        catch
        {
            connection.ProtectedKey = oldValue;
            connection.KeyInSecretStore = oldMarker;
            throw;
        }
    }

    private static async Task<string> RunAsync(string operation, Guid id, string? key, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("secret-tool")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        startInfo.ArgumentList.Add(operation);
        if (key != null) startInfo.ArgumentList.Add("--label=Lumi API key");
        foreach (var argument in new[] { "application", "Lumi", "connection", id.ToString("D") })
            startInfo.ArgumentList.Add(argument);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var process = new Process { StartInfo = startInfo };
        var started = false;
        try
        {
            token.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started) throw new UnavailableException();
            var output = process.StandardOutput.ReadToEndAsync(token);
            var error = process.StandardError.ReadToEndAsync(token);
            // Piping stdin keeps the key out of the command line and process environment.
            if (key != null) await process.StandardInput.WriteAsync(key.AsMemory(), token);
            await process.StandardInput.FlushAsync(token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            var value = await output;
            var diagnostic = await error;
            if (process.ExitCode == 0 && (operation != "lookup" || value.Length > 0)) return value;
            if (operation == "clear" && process.ExitCode == 1 && string.IsNullOrEmpty(diagnostic)) return "";
            throw new UnavailableException();
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested &&
            e is Win32Exception or IOException or OperationCanceledException)
        {
            throw new UnavailableException();
        }
        finally
        {
            if (started && !process.HasExited)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
        }
    }
}

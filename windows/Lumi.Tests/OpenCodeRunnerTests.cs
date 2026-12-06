using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Xunit;

namespace Lumi.Tests;

public sealed class OpenCodeRunnerTests
{
    [Theory]
    [InlineData("{\"type\":\"text\",\"part\":{\"text\":\"Привет\"}}", "Привет", null)]
    [InlineData("{\"type\":\"error\",\"error\":{\"data\":{\"message\":\"denied\"}}}", null, "denied")]
    [InlineData("{\"type\":\"error\",\"error\":false}", null, "error")]
    [InlineData("{\"type\":\"text\",\"part\":{\"text\":false}}", null, null)]
    [InlineData("{\"type\":\"tool_use\"}", null, null)]
    [InlineData("not JSON", null, null)]
    public void ParsesJsonLines(string line, string? text, string? error) =>
        Assert.Equal((text, error), OpenCodeRunner.ParseEvent(line));

    [Fact]
    public async Task StreamsInOrderAndDrainsStderrBeforeCompleting()
    {
        var runner = new OpenCodeRunner(() => Fixture(
            """printf '%s' '{"type":"text","part":{"text":"last"}}'""",
            """[Console]::Write('{"type":"text","part":{"text":"last"}}')"""));
        var (chunks, error) = await RunAsync(runner, "question");
        Assert.Equal(new[] { "first", "\n\nlast" }, chunks);
        Assert.Null(error);
    }

    [Fact]
    public async Task FailedPartialReplyNeverEntersHistory()
    {
        var attempt = 0;
        var runner = new OpenCodeRunner(() => ++attempt == 1
            ? Fixture("exit 7", "exit 7")
            : Fixture(
                """case "$prompt" in *FAILED_QUESTION*) exit 9;; esac""",
                """if ($prompt.Contains('FAILED_QUESTION')) { exit 9 }"""));
        var (partial, error) = await RunAsync(runner, "FAILED_QUESTION");
        Assert.Equal(new[] { "first" }, partial);
        Assert.Contains("exit 7", error);
        Assert.Contains("diagnostic", error);
        Assert.Null((await RunAsync(runner, "next")).Error);
    }

    [Fact]
    public async Task ZeroExitCanStillReportAJsonError()
    {
        var runner = new OpenCodeRunner(() => Fixture(
            """printf '%s' '{"type":"error","error":{"data":{"message":"denied"}}}'""",
            """[Console]::Write('{"type":"error","error":{"data":{"message":"denied"}}}')"""));
        Assert.Contains("denied", (await RunAsync(runner, "question")).Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DropsQueuedChunkAndCompletionAfterCancelOrReplacement(bool replace)
    {
        var runner = new OpenCodeRunner(() => Fixture("", ""));
        var callbacks = Channel.CreateUnbounded<Action>();
        runner.Ask("old", a => callbacks.Writer.TryWrite(a), _ => Assert.Fail("stale chunk"),
            _ => Assert.Fail("stale completion"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var chunk = await callbacks.Reader.ReadAsync(timeout.Token);
        var done = await callbacks.Reader.ReadAsync(timeout.Token);
        if (replace) Assert.Null((await RunAsync(runner, "new")).Error);
        else runner.Cancel();
        chunk();
        done();
    }

    [Fact]
    public async Task EarlyExitDuringLargeStdinWriteCompletesWithError()
    {
        var runner = new OpenCodeRunner(() =>
        {
            var psi = Fixture("", "");
            psi.ArgumentList[psi.ArgumentList.Count - 1] = "exit 7";
            return psi;
        });
        var (chunks, error) = await RunAsync(runner, new string('x', 256 * 1024));
        Assert.Empty(chunks);
        Assert.Contains("exit 7", error);
    }

    [Fact]
    public async Task RoleChangesPerTurnWithoutReplacingOrPollutingHistory()
    {
        var attempt = 0;
        var runner = new OpenCodeRunner(() => ++attempt == 1
            ? Fixture(
                """case "$prompt" in *ROLE_ONE*FIRST_QUESTION*) ;; *) exit 9;; esac""",
                """if ($prompt -notmatch '(?s)ROLE_ONE.*FIRST_QUESTION') { exit 9 }""")
            : Fixture(
                """case "$prompt" in *ROLE_ONE*) exit 9;; *ROLE_TWO*FIRST_QUESTION*first*SECOND_QUESTION*) ;; *) exit 9;; esac""",
                """if ($prompt -match 'ROLE_ONE' -or $prompt -notmatch '(?s)ROLE_TWO.*FIRST_QUESTION.*first.*SECOND_QUESTION') { exit 9 }"""));

        Assert.Null((await RunAsync(runner, "FIRST_QUESTION", "ROLE_ONE")).Error);
        Assert.Null((await RunAsync(runner, "SECOND_QUESTION", "ROLE_TWO")).Error);
    }

    [Fact]
    public async Task MissingBinaryCompletesWithError()
    {
        Assert.NotNull((await RunAsync(new OpenCodeRunner(() => null), "question")).Error);
    }

    private static async Task<(List<string> Chunks, string? Error)> RunAsync(OpenCodeRunner runner, string question, string? roleInstruction = null)
    {
        var callbacks = Channel.CreateUnbounded<Action>();
        var chunks = new List<string>();
        var completed = false;
        string? error = null;
        runner.Ask(question, a => callbacks.Writer.TryWrite(a), chunks.Add, value =>
        {
            Assert.False(completed);
            completed = true;
            error = value;
        }, roleInstruction);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            while (!completed) (await callbacks.Reader.ReadAsync(timeout.Token))();
            Assert.False(callbacks.Reader.TryRead(out _));
            return (chunks, error);
        }
        finally
        {
            if (!completed) runner.Cancel();
        }
    }

    private static ProcessStartInfo Fixture(string shellTail, string powerShellTail)
    {
        const string first = """{"type":"text","part":{"text":"first"}}""";
        var psi = new ProcessStartInfo();
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add($"""
                $prompt = [Console]::In.ReadToEnd()
                [Console]::Error.Write(('x' * 131072) + 'diagnostic')
                [Console]::WriteLine('{first}')
                {powerShellTail}
                """);
        }
        else
        {
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"""
                prompt=$(cat)
                printf '%131072sdiagnostic' '' >&2
                printf '%s\n' '{first}'
                {shellTail}
                """);
        }
        return psi;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Xunit;

namespace Lumi.Tests;

public sealed class ApiRunnerCancelTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static Connection Connection() => new() { Name = "t", BaseUrl = "https://lumi.test/v1", Model = "test-model" };

    [Fact]
    public async Task ReplacedRequestLeavesTheNewOneAlone()
    {
        using var first = new GatedSse("A1-partial", "A1-late");
        using var handler = new SseHandler(first, Complete("B-answer"));
        using var http = new HttpClient(handler);
        var runner = new ApiRunner(http);
        var events = new List<string>();
        var callbacks = Channel.CreateUnbounded<Action>();
        using var timeout = new CancellationTokenSource(Deadline);
        void Post(Action action) => callbacks.Writer.TryWrite(action);

        runner.Ask("Q1", Connection(), Post, t => events.Add("1:text:" + t), e => events.Add("1:done:" + e));
        (await callbacks.Reader.ReadAsync(timeout.Token))();
        await first.Waiting.Task.WaitAsync(timeout.Token);

        runner.Ask("Q2", Connection(), Post, t => events.Add("2:text:" + t), e => events.Add("2:done:" + e));
        await first.Cancelled.Task.WaitAsync(timeout.Token);
        (await callbacks.Reader.ReadAsync(timeout.Token))();
        (await callbacks.Reader.ReadAsync(timeout.Token))();

        Assert.Equal(new[] { "1:text:A1-partial", "2:text:B-answer", "2:done:" }, events);
        Assert.DoesNotContain("A1-partial", handler.Bodies[1]);
        Assert.DoesNotContain("Q1", handler.Bodies[1]);
        Assert.Contains("Q2", handler.Bodies[1]);
    }

    [Fact]
    public async Task FinishedRequestFeedsHistoryIntoTheNextOne()
    {
        using var handler = new SseHandler(Complete("B-answer"), Complete("C-answer"));
        using var http = new HttpClient(handler);
        var runner = new ApiRunner(http);

        Assert.Equal("B-answer", await AskAsync(runner, "Q2"));
        Assert.Equal("C-answer", await AskAsync(runner, "Q3"));

        var messages = Messages(handler.Bodies[1]);
        Assert.Equal(new[] { "system", "user", "assistant", "user" },
            messages.Select(message => (string?)message?["role"]));
        Assert.Equal(new[] { "Q2", "B-answer", "Q3" },
            messages.Skip(1).Select(message => (string?)message?["content"]));
    }

    [Fact]
    public async Task ChangingRoleMidstreamKeepsCurrentAnswerAndAffectsNextRequestOnly()
    {
        using var first = new GatedSse("part 1", " + part 2");
        using var handler = new SseHandler(first, Complete("next answer"));
        using var http = new HttpClient(handler);
        var runner = new ApiRunner(http);
        var settings = new Settings { RolePresetId = "concise" };
        var initialRole = settings.SelectedRole();
        var chunks = new List<string>();
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Ask("Q1", Connection(), a => a(), chunks.Add, e => done.TrySetResult(e), initialRole.Instruction);

        await first.Waiting.Task.WaitAsync(Deadline);
        Assert.Equal(new[] { "part 1" }, chunks);
        settings.RolePresetId = "translate";
        var nextRole = settings.SelectedRole();
        first.Release.TrySetResult();

        Assert.Null(await done.Task.WaitAsync(Deadline));
        Assert.Equal(new[] { "part 1", " + part 2" }, chunks);
        Assert.Equal("next answer", await AskAsync(runner, "Q2", nextRole.Instruction));

        var initial = Messages(handler.Bodies[0]);
        var next = Messages(handler.Bodies[1]);
        Assert.Contains(initialRole.Instruction, (string?)initial[0]?["content"]);
        Assert.DoesNotContain(nextRole.Instruction, (string?)initial[0]?["content"]);
        Assert.Contains(nextRole.Instruction, (string?)next[0]?["content"]);
        Assert.DoesNotContain(initialRole.Instruction, handler.Bodies[1]);
        Assert.Equal("part 1 + part 2", (string?)next[2]?["content"]);
    }

    private static JsonArray Messages(string body) => JsonNode.Parse(body)!["messages"]!.AsArray();

    private static async Task<string> AskAsync(ApiRunner runner, string question, string? instruction = null)
    {
        var text = new StringBuilder();
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Ask(question, Connection(), a => a(), chunk => text.Append(chunk), e => done.TrySetResult(e), instruction);
        Assert.Null(await done.Task.WaitAsync(Deadline));
        return text.ToString();
    }

    private static string Sse(string text) =>
        $"data: {{\"choices\":[{{\"delta\":{{\"content\":{System.Text.Json.JsonSerializer.Serialize(text)}}}}}]}}\n\n";

    private static MemoryStream Complete(string text) => new(Encoding.UTF8.GetBytes(Sse(text) + "data: [DONE]\n\n"));

    private sealed class SseHandler(params Stream[] responses) : HttpMessageHandler
    {
        internal readonly List<string> Bodies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var response = responses[Bodies.Count];
            Bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(response) };
        }
    }

    private sealed class GatedSse(string first, string last) : MemoryStream(Encoding.UTF8.GetBytes(Sse(first) + Sse(last) + "data: [DONE]\n\n"))
    {
        private readonly int _firstLength = Encoding.UTF8.GetByteCount(Sse(first));
        internal readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < _firstLength)
                return await base.ReadAsync(buffer[..Math.Min(buffer.Length, _firstLength - (int)Position)], cancellationToken);

            Waiting.TrySetResult();
            try { await Release.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException)
            {
                Cancelled.TrySetResult();
                throw;
            }
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}

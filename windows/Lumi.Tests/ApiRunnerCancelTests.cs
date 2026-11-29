using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Lumi.Tests;

/// C1: a cancelled/replaced request must not touch the bar or the history of the new one.
/// Drives ApiRunner against a local SSE server: the first answer streams slowly and is
/// replaced mid-flight; the second must complete cleanly, alone, and with clean history.
public class ApiRunnerCancelTests : IDisposable
{
    private readonly HttpListener _server;
    private readonly string _baseUrl;
    private readonly List<string> _bodies = new();
    private readonly object _lock = new();

    public ApiRunnerCancelTests()
    {
        var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var free = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        _baseUrl = $"http://127.0.0.1:{free}/v1";
        _server = new HttpListener();
        _server.Prefixes.Add($"http://127.0.0.1:{free}/");
        _server.Start();
        Task.Run(Loop);
    }

    public void Dispose()
    {
        _server.Stop();
        _server.Close();
    }

    private async Task Loop()
    {
        while (true)
        {
            HttpListenerContext ctx;
            try { ctx = await _server.GetContextAsync(); }
            catch { return; } // stopped
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private async Task Handle(HttpListenerContext ctx)
    {
        try
        {
            string body;
            using (var reader = new System.IO.StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                body = await reader.ReadToEndAsync();
            lock (_lock) _bodies.Add(body);

            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.Add("Cache-Control", "no-cache");
            if (body.Contains("Q1"))
            {
                // A slow, never-ending answer: it will be cancelled mid-flight.
                for (var i = 0; i < 200; i++)
                {
                    var chunk = Encoding.UTF8.GetBytes(Sse($"A1-{i}"));
                    await ctx.Response.OutputStream.WriteAsync(chunk, 0, chunk.Length);
                    await ctx.Response.OutputStream.FlushAsync();
                    await Task.Delay(150);
                }
            }
            else
            {
                var chunk = Encoding.UTF8.GetBytes(Sse("B-answer") + "data: [DONE]\n\n");
                await ctx.Response.OutputStream.WriteAsync(chunk, 0, chunk.Length);
            }
            ctx.Response.OutputStream.Close();
        }
        catch
        {
            // The client hung up (cancelled): that is the point of the test.
        }
    }

    private static string Sse(string text)
    {
        var delta = System.Text.Json.Nodes.JsonObject.Parse(
            $"{{\"choices\":[{{\"delta\":{{\"content\":\"{text}\"}}}}]}}")!.ToJsonString();
        return $"data: {delta}\n\n";
    }

    private async Task WaitFor(Func<bool> ok, string what)
    {
        for (var i = 0; i < 250 && !ok(); i++) await Task.Delay(20);
        Assert.True(ok(), "Timed out waiting for " + what);
    }

    [Fact]
    public async Task ReplacedRequestLeavesTheNewOneAlone()
    {
        var runner = new ApiRunner();
        var conn = new Connection { Name = "t", BaseUrl = _baseUrl, Model = "test-model" };
        var events = new List<string>();
        void Add(string e) { lock (events) events.Add(e); }

        runner.Ask("Q1", conn, post: a => a(),
            onText: t => Add("1:text:" + t),
            onDone: e => Add("1:done:" + (e ?? "null")));

        await WaitFor(() => { lock (events) return events.Any(x => x.StartsWith("1:text:")); },
            "the first chunk of Q1");
        int firstEventsAtReplace;
        lock (events) firstEventsAtReplace = events.Count(x => x.StartsWith("1:"));

        runner.Ask("Q2", conn, post: a => a(),
            onText: t => Add("2:text:" + t),
            onDone: e => Add("2:done:" + (e ?? "null")));

        await WaitFor(() => { lock (events) return events.Any(x => x == "2:done:null"); },
            "Q2 to finish");
        await Task.Delay(500); // room for any stray late callback — there must be none

        lock (events)
        {
            Assert.Equal(firstEventsAtReplace, events.Count(x => x.StartsWith("1:")));
            Assert.Equal("2:text:B-answer", events.Single(x => x.StartsWith("2:text:")));
            Assert.Equal("2:done:null", events.Single(x => x.StartsWith("2:done:")));
        }

        List<string> bodies;
        lock (_lock) bodies = _bodies.ToList();
        var second = Assert.Single(bodies, b => b.Contains("Q2"));
        Assert.DoesNotContain("A1-", second);          // no partial answer leaked into the new request
        Assert.Contains("Q2", second);
        Assert.Equal(2, bodies.Count(b => b.Contains("Q1") || b.Contains("Q2")));
    }

    [Fact]
    public async Task FinishedRequestFeedsHistoryIntoTheNextOne()
    {
        var runner = new ApiRunner();
        var conn = new Connection { Name = "t", BaseUrl = _baseUrl, Model = "test-model" };

        var done1 = new TaskCompletionSource();
        runner.Ask("Q2", conn, post: a => a(), onText: _ => { },
            onDone: e => done1.TrySetResult());
        await done1.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var done2 = new TaskCompletionSource();
        runner.Ask("Q3", conn, post: a => a(), onText: _ => { },
            onDone: e => done2.TrySetResult());
        await done2.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300);

        List<string> bodies;
        lock (_lock) bodies = _bodies.ToList();
        var third = Assert.Single(bodies, b => b.Contains("Q3"));
        Assert.Contains("B-answer", third); // the finished answer is in the history
        Assert.Contains("Q2", third);
    }
}

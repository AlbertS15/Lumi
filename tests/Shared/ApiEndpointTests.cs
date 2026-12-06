using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Lumi.Tests;

public sealed class ApiEndpointTests
{
    [Theory]
    [InlineData("https://api.example.test/v1", "https://api.example.test/v1/chat/completions")]
    [InlineData("https://localhost:8443/v1", "https://localhost:8443/v1/chat/completions")]
    [InlineData("http://localhost:11434/v1/", "http://127.0.0.1:11434/v1/chat/completions")]
    [InlineData("http://127.0.0.1:1234/v1", "http://127.0.0.1:1234/v1/chat/completions")]
    [InlineData("http://[::1]:1234/v1", "http://[::1]:1234/v1/chat/completions")]
    [InlineData("http://[::ffff:127.0.0.1]:1234/v1", "http://[::ffff:127.0.0.1]:1234/v1/chat/completions")]
    [InlineData("http://128.0.0.1:8080", null)]
    [InlineData("HTTP://LOCALHOST:8080/v1", "http://127.0.0.1:8080/v1/chat/completions")]
    [InlineData("https://API.OPENAI.COM:443/v1", "https://api.openai.com:443/v1/chat/completions")]
    [InlineData("http://api.example.test/v1", null)]
    [InlineData("http://localhost.example.test/v1", null)]
    [InlineData("http://192.168.1.10:1234/v1", null)]
    [InlineData("http://0.0.0.0:1234/v1", null)]
    [InlineData("http://localhost@example.test/v1", null)]
    [InlineData("ftp://localhost/v1", null)]
    [InlineData("file:///etc/passwd", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("not a URL", null)]
    public async Task ValidatesTheEndpointBeforeSendingCredentials(string address, string? expectedUrl)
    {
        Assert.Equal(expectedUrl != null, Connection.TryGetApiBaseUri(address, out _));
        using var handler = new CaptureHandler();
        using var http = new HttpClient(handler);
        var runner = new ApiRunner(http);
        var connection = new Connection { BaseUrl = address, Model = "test", Key = "test-key" };
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        runner.Ask("test", connection, action => action(), _ => { }, error => done.TrySetResult(error));
        var result = await done.Task.WaitAsync(deadline.Token);

        if (expectedUrl == null)
        {
            Assert.Equal(AnswerText.ApiAddressRequirement, result);
            Assert.Null(handler.Url);
            Assert.Null(handler.Authorization);
        }
        else
        {
            Assert.Null(result);
            Assert.Equal(new Uri(expectedUrl), handler.Url);
            Assert.Equal("Bearer test-key", handler.Authorization);
        }
    }

    [Fact]
    public void SavingAnExternalHttpConnectionLeavesSettingsUnchanged()
    {
        var settings = new Settings();
        var connection = new Connection { BaseUrl = "http://api.example.test/v1" };

        Assert.Throws<ArgumentException>(() => settings.Add(connection));
        Assert.Empty(settings.Connections);
        Assert.Equal("claude:", settings.Choice);
    }

    [Theory]
    [InlineData("https://api.giga.chat/v1", true)]
    [InlineData("https://ngw.devices.sberbank.ru:9443/api/v2/oauth", true)]
    [InlineData("https://evilgiga.chat/v1", false)]
    [InlineData("https://sberbank.ru.evil.com/v1", false)]
    [InlineData("https://api.openai.com/v1", false)]
    [InlineData("not a URL", false)]
    public void GigaChatHandlesOnlyAllowedHosts(string url, bool expected)
    {
        Assert.Equal(expected, GigaChat.Handles(url));
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        internal Uri? Url { get; private set; }
        internal string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\ndata: [DONE]\n\n"),
            });
        }
    }
}

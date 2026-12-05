using System.Diagnostics;
using Xunit;

namespace Lumi.Tests;

public sealed class ClaudeToolArgumentsTests
{
    [Fact]
    public void ARegularRequestDisablesToolsAndIgnoresConfiguredMcpServers()
    {
        var startInfo = new ProcessStartInfo("claude");
        ClaudeRunner.AddToolArguments(startInfo);

        Assert.Equal(new[] { "--strict-mcp-config", "--tools", "" }, startInfo.ArgumentList);
    }

    [Fact]
    public void ExplicitWebAccessAllowsOnlyWebSearchAndWebFetch()
    {
        var startInfo = new ProcessStartInfo("claude");
        ClaudeRunner.AddToolArguments(startInfo, allowWeb: true);

        Assert.Equal(new[] { "--strict-mcp-config", "--tools", "WebSearch,WebFetch", "--allowedTools", "WebSearch,WebFetch" },
            startInfo.ArgumentList);
    }
}

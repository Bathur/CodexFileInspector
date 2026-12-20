using CodexFileInspector.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Xunit;

namespace CodexFileInspector.Tests;

public sealed class HttpConsoleFormatterTests
{
    private const string Missing = "LogNoHandlerFoundForRequest";
    private const string Failure = "LogRequestHandlerException";
    private static readonly McpProtocolException NotFound = new("missing", McpErrorCode.MethodNotFound);

    [Theory]
    [InlineData("resources/list")]
    [InlineData("resources/templates/list")]
    public void Only_the_missing_handler_warning_pair_is_quiet(string method)
    {
        Assert.True(IsQuiet(method, Missing));
        Assert.True(IsQuiet(method, Failure, NotFound));

        Assert.False(IsQuiet(method, Missing, level: LogLevel.Error));
        Assert.False(IsQuiet(method, Missing, category: "Another.Server"));
        Assert.False(IsQuiet(method, Missing, field: "EndpointName"));
        Assert.False(IsQuiet(method, "UnknownEvent"));
        Assert.False(IsQuiet(method, Missing, NotFound));
        Assert.False(IsQuiet(method, Failure));
        Assert.False(IsQuiet(method, Failure, new InvalidOperationException()));
        Assert.False(IsQuiet(method, Failure, new McpProtocolException("failure", McpErrorCode.InternalError)));
    }

    [Theory]
    [InlineData("resources/read")]
    [InlineData("resources/list/extra")]
    [InlineData("RESOURCES/LIST")]
    [InlineData("prompts/list")]
    [InlineData("tools/call")]
    public void Other_methods_remain_visible(string method)
    {
        Assert.False(IsQuiet(method, Missing));
        Assert.False(IsQuiet(method, Failure, NotFound));
    }

    private static bool IsQuiet(string method, string eventName, Exception? error = null,
        LogLevel level = LogLevel.Warning, string? category = null, string field = "Method")
    {
        KeyValuePair<string, object?>[] state = [new(field, method)];
        LogEntry<KeyValuePair<string, object?>[]> entry = new(
            level, category ?? typeof(McpServer).FullName!, new EventId(0, eventName), state, error,
            static (_, _) => throw new InvalidOperationException("Filtering must not render the log message."));
        return HttpConsoleFormatter.IsResourceProbe(in entry);
    }
}

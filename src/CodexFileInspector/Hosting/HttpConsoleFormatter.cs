using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace CodexFileInspector.Hosting;

internal sealed class HttpConsoleFormatter(IServiceProvider services) : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "file-inspector-http";

    // Resolve after the console provider has created all formatters, including this one.
    private readonly Lazy<ConsoleFormatter> _standard = new(() =>
        services.GetServices<ConsoleFormatter>().Single(formatter => formatter.Name == ConsoleFormatterNames.Simple));

    public override void Write<TState>(
        in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        if (!IsResourceProbe(in logEntry))
        {
            _standard.Value.Write(in logEntry, scopeProvider, textWriter);
        }
    }

    // The MCP SDK logs both dispatch and exception events on a missing method.
    // Keep the protocol response and fail open on unfamiliar logging shapes.
    internal static bool IsResourceProbe<TState>(in LogEntry<TState> entry)
    {
        if (entry.LogLevel != LogLevel.Warning || entry.Category != typeof(McpServer).FullName)
        {
            return false;
        }

        bool missing = entry.EventId.Name switch
        {
            "LogNoHandlerFoundForRequest" => entry.Exception is null,
            "LogRequestHandlerException" => entry.Exception is McpProtocolException { ErrorCode: McpErrorCode.MethodNotFound },
            _ => false,
        };
        if (missing && entry.State is IReadOnlyList<KeyValuePair<string, object?>> fields)
        {
            foreach (var field in fields)
            {
                if (field.Key == "Method")
                {
                    return field.Value is "resources/list" or "resources/templates/list";
                }
            }
        }

        return false;
    }
}

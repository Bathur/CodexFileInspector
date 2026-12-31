using System.Text.Json;
using System.Text.Json.Nodes;
using CodexFileInspector.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace CodexFileInspector.Tests;

public sealed class StdioServerTests
{
    [Theory]
    [InlineData("empty")]
    [InlineData("valid")]
    [InlineData("malformed")]
    [InlineData("environment")]
    public async Task Consumer_application_configuration_does_not_affect_server_startup(string configuration)
    {
        using TestWorkspace workspace = new();
        string content = configuration == "valid"
            ? "{\"Logging\":{\"LogLevel\":{\"Default\":\"None\"}}}"
            : "{ not valid JSON";
        if (configuration != "empty")
        {
            string name = configuration == "environment" ? "appsettings.Audit.json" : "appsettings.json";
            await File.WriteAllTextAsync(workspace.PathFor(name), content, TestContext.Current.CancellationToken);
        }

        string input = workspace.PathFor("sample.txt");
        await File.WriteAllTextAsync(input, "readable from an unrelated cwd", TestContext.Current.CancellationToken);
        StdioClientTransportOptions transportOptions = new()
        {
            Name = "Codex File Inspector consumer configuration regression",
            Command = ResolveServerExecutable(),
            WorkingDirectory = workspace.Root,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
        };
        transportOptions.EnvironmentVariables["DOTNET_ENVIRONMENT"] = "Audit";

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        await using McpClient client = await McpClient.CreateAsync(
            new StdioClientTransport(transportOptions), cancellationToken: timeout.Token);

        IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Equal(["glob", "grep", "list_directory", "read_file"],
            tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        AssertWireMetadata(client, tools);
        CallToolResult result = await client.CallToolAsync("read_file",
            new Dictionary<string, object?> { ["path"] = input }, cancellationToken: timeout.Token);
        Assert.False(result.IsError);
        Assert.Equal("readable from an unrelated cwd", result.StructuredContent?.GetProperty("content").GetString());
    }

    [Fact]
    public async Task Server_negotiates_and_invokes_all_four_tools_over_stdio()
    {
        using TestWorkspace workspace = new();
        string filePath = workspace.PathFor("sample.txt");
        await File.WriteAllTextAsync(filePath, "one\ntwo", TestContext.Current.CancellationToken);
        string serverExecutable = ResolveServerExecutable();
        List<string> standardError = [];
        StdioClientTransportOptions options = new()
        {
            Name = "Codex File Inspector integration test",
            Command = serverExecutable,
            WorkingDirectory = AppContext.BaseDirectory,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            StandardErrorLines = standardError.Add,
        };

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        await using McpClient client = await McpClient.CreateAsync(
            new StdioClientTransport(options),
            cancellationToken: timeout.Token);

        IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Equal(
            ["glob", "grep", "list_directory", "read_file"],
            tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        AssertWireMetadata(client, tools);

        CallToolResult read = await client.CallToolAsync(
            "read_file",
            new Dictionary<string, object?> { ["path"] = filePath },
            cancellationToken: timeout.Token);
        Assert.False(read.IsError);
        Assert.Equal("success", read.StructuredContent?.GetProperty("status").GetString());
        Assert.Equal("one\ntwo", read.StructuredContent?.GetProperty("content").GetString());

        CallToolResult list = await client.CallToolAsync(
            "list_directory",
            new Dictionary<string, object?> { ["path"] = workspace.Root },
            cancellationToken: timeout.Token);
        Assert.False(list.IsError);
        Assert.Equal("sample.txt", list.StructuredContent?.GetProperty("entries")[0].GetProperty("name").GetString());

        CallToolResult glob = await client.CallToolAsync(
            "glob",
            new Dictionary<string, object?>
            {
                ["path"] = workspace.Root,
                ["include_globs"] = new[] { "**/*.txt" },
                ["respect_ignore_files"] = false,
            },
            cancellationToken: timeout.Token);
        Assert.False(glob.IsError);
        Assert.Equal(filePath, glob.StructuredContent?.GetProperty("paths")[0].GetString());

        CallToolResult grep = await client.CallToolAsync(
            "grep",
            new Dictionary<string, object?>
            {
                ["path"] = workspace.Root,
                ["pattern"] = "two",
                ["pattern_kind"] = "literal",
                ["respect_ignore_files"] = false,
            },
            cancellationToken: timeout.Token);
        Assert.False(grep.IsError);
        Assert.Equal(1, grep.StructuredContent?.GetProperty("returned_results").GetInt32());

        CallToolResult invalid = await client.CallToolAsync(
            "read_file",
            new Dictionary<string, object?> { ["path"] = "relative.txt" },
            cancellationToken: timeout.Token);
        Assert.True(invalid.IsError);
        Assert.Equal("path_not_absolute", invalid.StructuredContent?.GetProperty("error").GetProperty("code").GetString());
        TextContentBlock invalidText = Assert.IsType<TextContentBlock>(Assert.Single(invalid.Content));
        Assert.Equal(invalid.StructuredContent?.GetRawText(), invalidText.Text);

        CallToolResult missing = await client.CallToolAsync(
            "read_file",
            new Dictionary<string, object?> { ["path"] = workspace.PathFor("missing.txt") },
            cancellationToken: timeout.Token);
        Assert.True(missing.IsError);
        Assert.Equal("path_missing", missing.StructuredContent?.GetProperty("error").GetProperty("code").GetString());
        Assert.False(missing.StructuredContent?.GetProperty("error").GetProperty("retryable").GetBoolean());

        Assert.DoesNotContain(standardError, line => line.Contains("fail", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Discovery_probe_allows_legacy_initialization_on_the_same_stdio_connection()
    {
        StdioClientTransport stdio = new(new StdioClientTransportOptions
        {
            Command = ResolveServerExecutable(),
            WorkingDirectory = AppContext.BaseDirectory,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
        });
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        await using ITransport connection = await stdio.ConnectAsync(timeout.Token);
        JsonRpcResponse discovery = await RequestAsync(1, "server/discover", JsonNode.Parse("""
            { "_meta": {
                "io.modelcontextprotocol/protocolVersion": "2026-07-28",
                "io.modelcontextprotocol/clientInfo": { "name": "fallback-test", "version": "1" },
                "io.modelcontextprotocol/clientCapabilities": {}
            } }
            """));
        Assert.Contains(discovery.Result!["supportedVersions"]!.AsArray(),
            version => version?.GetValue<string>() == "2026-07-28");

        JsonRpcResponse initialized = await RequestAsync(2, "initialize", JsonNode.Parse("""
            { "protocolVersion": "2025-06-18", "capabilities": {},
              "clientInfo": { "name": "fallback-test", "version": "1" } }
            """));
        Assert.Equal("2025-06-18", initialized.Result!["protocolVersion"]!.GetValue<string>());

        async Task<JsonRpcResponse> RequestAsync(int id, string method, JsonNode? parameters)
        {
            RequestId requestId = new(id);
            await connection.SendMessageAsync(new JsonRpcRequest
            {
                Id = requestId, Method = method, Params = parameters,
            }, timeout.Token);
            JsonRpcResponse response = Assert.IsType<JsonRpcResponse>(await connection.MessageReader.ReadAsync(timeout.Token));
            Assert.Equal(requestId, response.Id);
            return response;
        }
    }

    [Fact]
    public async Task Server_accepts_an_initialize_era_client()
    {
        string serverExecutable = ResolveServerExecutable();
        StdioClientTransportOptions transportOptions = new()
        {
            Name = "Codex File Inspector legacy integration test",
            Command = serverExecutable,
            WorkingDirectory = AppContext.BaseDirectory,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
        };
        McpClientOptions clientOptions = new()
        {
            ProtocolVersion = "2025-06-18",
        };

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        await using McpClient client = await McpClient.CreateAsync(
            new StdioClientTransport(transportOptions),
            clientOptions,
            cancellationToken: timeout.Token);

        IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: timeout.Token);

        Assert.Equal(
            ["glob", "grep", "list_directory", "read_file"],
            tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        AssertWireMetadata(client, tools);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2025-06-18")]
    public async Task Root_relative_filters_work_with_an_unrelated_server_working_directory(string? protocolVersion)
    {
        using RootRelativeGlobFixture fixture = new();
        StdioClientTransportOptions transportOptions = new()
        {
            Name = "Codex File Inspector root-relative filter regression",
            Command = ResolveServerExecutable(),
            WorkingDirectory = AppContext.BaseDirectory,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
        };
        Assert.NotEqual(fixture.SearchRoot, transportOptions.WorkingDirectory);
        McpClientOptions? clientOptions = protocolVersion is null
            ? null
            : new() { ProtocolVersion = protocolVersion };
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await using McpClient client = await McpClient.CreateAsync(
            new StdioClientTransport(transportOptions), clientOptions, cancellationToken: timeout.Token);

        foreach (string tool in new[] { "glob", "grep" })
        {
            foreach (bool exclude in new[] { false, true })
            {
                foreach (bool recursive in new[] { false, true })
                {
                    string pattern = recursive ? "**/Character/LyraHeroComponent.cpp" : "Character/LyraHeroComponent.cpp";
                    Dictionary<string, object?> arguments = new()
                    {
                        ["path"] = fixture.SearchRoot,
                        ["include_globs"] = new[] { exclude ? "**/*.cpp" : pattern },
                        ["max_results"] = 5,
                    };
                    if (exclude)
                    {
                        arguments["exclude_globs"] = new[] { pattern };
                    }

                    if (tool == "grep")
                    {
                        arguments["pattern"] = "HandleChangeInitState";
                        arguments["pattern_kind"] = "literal";
                    }

                    CallToolResult result = await client.CallToolAsync(tool, arguments, cancellationToken: timeout.Token);
                    Assert.False(result.IsError);
                    Assert.Equal("success", result.StructuredContent?.GetProperty("status").GetString());
                    string[] actual = tool == "glob"
                        ? result.StructuredContent!.Value.GetProperty("paths").EnumerateArray()
                            .Select(path => path.GetString()!).ToArray()
                        : result.StructuredContent!.Value.GetProperty("blocks").EnumerateArray()
                            .Select(block => block.GetProperty("path").GetString()!).ToArray();
                    string[] expected = (exclude, recursive) switch
                    {
                        (false, false) => [fixture.Target],
                        (false, true) => [fixture.Target, fixture.Descendant],
                        (true, false) => [fixture.Keep, fixture.Descendant],
                        (true, true) => [fixture.Keep],
                    };
                    Assert.Equal(expected.Order(StringComparer.Ordinal), actual);
                    Assert.Equal(expected.Length, result.StructuredContent?.GetProperty("total_results").GetInt32());
                }
            }
        }
    }

    private static void AssertWireMetadata(McpClient client, IList<McpClientTool> tools)
    {
        WireContractSnapshot.AssertMetadata(client, tools);
        Assert.Equal(ServerInstructions.Text, client.ServerInstructions);
        foreach (Tool expected in ToolContractCatalog.Create().Select(tool => tool.ProtocolTool))
        {
            Tool actual = tools.Single(tool => tool.Name == expected.Name).ProtocolTool;
            Assert.Equal(expected.Title, actual.Title);
            Assert.Equal(expected.Description, actual.Description);
            Assert.True(JsonElement.DeepEquals(expected.InputSchema, actual.InputSchema));
            Assert.NotNull(expected.OutputSchema);
            Assert.NotNull(actual.OutputSchema);
            Assert.True(JsonElement.DeepEquals(expected.OutputSchema.Value, actual.OutputSchema.Value));
            Assert.Equal(expected.Annotations?.ReadOnlyHint, actual.Annotations?.ReadOnlyHint);
            Assert.Equal(expected.Annotations?.DestructiveHint, actual.Annotations?.DestructiveHint);
            Assert.Equal(expected.Annotations?.IdempotentHint, actual.Annotations?.IdempotentHint);
            Assert.Equal(expected.Annotations?.OpenWorldHint, actual.Annotations?.OpenWorldHint);
        }
    }

    private static string ResolveServerExecutable() =>
        Environment.GetEnvironmentVariable("CODEX_FILE_INSPECTOR_SERVER_PATH") is { Length: > 0 } configured
            ? Path.GetFullPath(configured)
            : Path.Combine(AppContext.BaseDirectory, "CodexFileInspector.exe");
}

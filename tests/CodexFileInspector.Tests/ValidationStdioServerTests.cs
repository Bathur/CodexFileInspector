using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace CodexFileInspector.Tests;

public sealed class ValidationStdioServerTests
{
    [Theory]
    [InlineData("pattern_kind", "grep", "invalid_argument")]
    [InlineData("output_mode", "grep", "invalid_argument")]
    [InlineData("include_globs", "glob", "invalid_argument")]
    [InlineData("path", "read_file", "invalid_path")]
    public async Task Invalid_wire_arguments_return_non_retryable_typed_errors(
        string field,
        string tool,
        string expectedCode)
    {
        using TestWorkspace workspace = new();
        string filePath = workspace.PathFor("sample.txt");
        await File.WriteAllTextAsync(filePath, "MATCH\n", TestContext.Current.CancellationToken);
        StdioClientTransportOptions transportOptions = new()
        {
            Name = "Codex File Inspector input validation regression",
            Command = ResolveServerExecutable(),
            WorkingDirectory = workspace.Root,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
        };

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        await using McpClient client = await McpClient.CreateAsync(
            new StdioClientTransport(transportOptions), cancellationToken: timeout.Token);

        Dictionary<string, object?> arguments = new()
        {
            ["path"] = tool == "glob" ? workspace.Root : filePath,
        };
        if (tool == "grep")
        {
            arguments["pattern"] = "MATCH";
            arguments["pattern_kind"] = "literal";
            arguments["output_mode"] = "matches";
        }
        else if (tool == "glob")
        {
            arguments["include_globs"] = new[] { "*.txt" };
            arguments["respect_ignore_files"] = false;
        }

        CallToolResult valid = await client.CallToolAsync(tool, arguments, cancellationToken: timeout.Token);
        Assert.False(valid.IsError);
        Assert.Equal("success", valid.StructuredContent?.GetProperty("status").GetString());
        if (tool == "read_file")
        {
            Assert.Equal("MATCH", valid.StructuredContent?.GetProperty("content").GetString());
        }
        else
        {
            Assert.Equal(1, valid.StructuredContent?.GetProperty("returned_results").GetInt32());
        }

        // Keep these values as raw wire arguments, rather than pre-validating
        // or converting them to the Server's enum/request types in the test.
        arguments[field] = field switch
        {
            "pattern_kind" or "output_mode" => 999,
            "include_globs" => null,
            "path" => workspace.PathFor("bad\u0001name.txt"),
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        CallToolResult invalid = await client.CallToolAsync(tool, arguments, cancellationToken: timeout.Token);
        Assert.True(invalid.IsError);
        Assert.NotNull(invalid.StructuredContent);
        JsonElement output = invalid.StructuredContent.Value;
        Assert.Equal("error", output.GetProperty("status").GetString());
        JsonElement error = output.GetProperty("error");
        Assert.Equal(expectedCode, error.GetProperty("code").GetString());
        Assert.Equal(field, error.GetProperty("field").GetString());
        Assert.False(error.GetProperty("retryable").GetBoolean());
        TextContentBlock text = Assert.IsType<TextContentBlock>(Assert.Single(invalid.Content));
        Assert.Equal(output.GetRawText(), text.Text);
    }

    [Theory]
    [InlineData("2025-06-18")]
    [InlineData("2026-07-28")]
    public async Task Errors_use_only_validated_logical_paths(string protocolVersion)
    {
        using TestWorkspace workspace = new();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await using McpClient client = await CreateClientAsync(workspace, protocolVersion, timeout.Token);
        foreach (string tool in new[] { "read_file", "list_directory", "grep", "glob" })
        {
            Dictionary<string, object?> args = new() { ["path"] = workspace.PathFor(@".\missing.txt") };
            if (tool == "grep")
            {
                args["pattern"] = "match";
                args["pattern_kind"] = "literal";
            }
            else if (tool == "glob")
            {
                args["include_globs"] = new[] { "*.txt" };
            }

            CallToolResult missing = await client.CallToolAsync(tool, args, cancellationToken: timeout.Token);
            JsonElement error = missing.StructuredContent!.Value.GetProperty("error");
            Assert.Equal("path_missing", error.GetProperty("code").GetString());
            Assert.Equal(workspace.PathFor("missing.txt"), error.GetProperty("path").GetString());

            args["path"] = "unvalidated";
            args[tool == "read_file" ? "line_count" : tool == "list_directory" ? "max_entries" : "max_results"] = 0;
            CallToolResult invalid = await client.CallToolAsync(tool, args, cancellationToken: timeout.Token);
            error = invalid.StructuredContent!.Value.GetProperty("error");
            Assert.Equal("invalid_argument", error.GetProperty("code").GetString());
            Assert.False(error.TryGetProperty("path", out _));
        }
    }

    [Theory]
    [InlineData("2025-06-18")]
    [InlineData("2026-07-28")]
    public async Task Inert_globs_fail_explicitly_while_literal_hash_patterns_work(string protocolVersion)
    {
        using TestWorkspace workspace = new();
        await File.WriteAllTextAsync(workspace.PathFor("normal.txt"), "match", TestContext.Current.CancellationToken);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await using McpClient client = await CreateClientAsync(workspace, protocolVersion, timeout.Token);
        foreach (string tool in new[] { "grep", "glob" })
        {
            Dictionary<string, object?> args = new()
            {
                ["path"] = workspace.Root,
                ["include_globs"] = new[] { "*.txt" },
            };
            if (tool == "grep")
            {
                args["pattern_kind"] = "literal";
                args["pattern"] = "match";
                args["output_mode"] = "files_with_matches";
            }

            foreach ((string field, string glob) in new[]
            {
                ("include_globs", "#*.txt"), ("include_globs", "  "), ("exclude_globs", "\t\u00a0"),
            })
            {
                args[field] = new[] { "*.cs", glob };
                CallToolResult invalid = await client.CallToolAsync(tool, args, cancellationToken: timeout.Token);
                Assert.True(invalid.IsError);
                JsonElement error = invalid.StructuredContent!.Value.GetProperty("error");
                Assert.Equal("invalid_pattern", error.GetProperty("code").GetString());
                Assert.False(error.GetProperty("retryable").GetBoolean());
                Assert.Equal(field, error.GetProperty("field").GetString());
                Assert.Equal(1, error.GetProperty("index").GetInt32());
                if (glob.StartsWith('#'))
                {
                    Assert.Contains("[#]", error.GetProperty("message").GetString());
                }

                args.Remove(field);
                args["include_globs"] = new[] { "*.txt" };
            }

            args["include_globs"] = new[] { "[#]*.txt" };
            CallToolResult absent = await client.CallToolAsync(tool, args, cancellationToken: timeout.Token);
            Assert.Empty(absent.StructuredContent!.Value.GetProperty("paths").EnumerateArray());
            string literal = workspace.PathFor("#literal.txt");
            await File.WriteAllTextAsync(literal, "match", TestContext.Current.CancellationToken);
            CallToolResult found = await client.CallToolAsync(tool, args, cancellationToken: timeout.Token);
            Assert.Equal(literal, Assert.Single(found.StructuredContent!.Value.GetProperty("paths").EnumerateArray()).GetString());

            args["include_globs"] = new[] { "*.txt" };
            args["exclude_globs"] = new[] { "#*.txt" };
            CallToolResult excluded = await client.CallToolAsync(tool, args, cancellationToken: timeout.Token);
            Assert.Equal(workspace.PathFor("normal.txt"),
                Assert.Single(excluded.StructuredContent!.Value.GetProperty("paths").EnumerateArray()).GetString());
            File.Delete(literal);
        }
    }

    private static async Task<McpClient> CreateClientAsync(
        TestWorkspace workspace, string protocolVersion, CancellationToken cancellationToken) =>
        await McpClient.CreateAsync(
            new StdioClientTransport(new StdioClientTransportOptions
            {
                Command = ResolveServerExecutable(),
                WorkingDirectory = workspace.Root,
                InheritEnvironmentVariables = false,
                EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
                ShutdownTimeout = TimeSpan.FromSeconds(5),
            }),
            new McpClientOptions { ProtocolVersion = protocolVersion },
            cancellationToken: cancellationToken);

    private static string ResolveServerExecutable() =>
        Environment.GetEnvironmentVariable("CODEX_FILE_INSPECTOR_SERVER_PATH") is { Length: > 0 } configured
            ? Path.GetFullPath(configured)
            : Path.Combine(AppContext.BaseDirectory, "CodexFileInspector.exe");
}

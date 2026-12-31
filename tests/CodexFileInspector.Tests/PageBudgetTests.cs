using System.Text;
using System.Text.Json;
using CodexFileInspector.Contracts;
using CodexFileInspector.DirectoryListing;
using CodexFileInspector.Globbing;
using CodexFileInspector.Platform;
using CodexFileInspector.Searching;
using Xunit;

namespace CodexFileInspector.Tests;

public sealed class PageBudgetTests
{
    private const string Root = @"C:\root";

    [Theory]
    [InlineData(0, 96)]
    [InlineData(2, 96)]
    [InlineData(20, 4096)]
    public async Task Dense_match_pages_keep_the_longest_prefix_without_quadratic_allocations(int context, int width)
    {
        string line = "x" + new string('a', width - 1);
        TestFileSystemPlatform fs = new() { Attributes = FileAttributes.Directory };
        TestRipgrepRunner runner = new()
        {
            Records = Enumerable.Range(1, 1001).Select(i => Match(Root + @"\lines.txt", i, line)).ToArray(),
        };
        GrepService service = new(fs, new(fs), runner);
        GrepRequest request = new(Root, "x", PatternKind.Literal, ContextLines: context, MaxResults: 1000);
        CancellationToken token = TestContext.Current.CancellationToken;
        long before = GC.GetAllocatedBytesForCurrentThread();
        GrepOutput page = await service.SearchAsync(request, token);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(bytes, 1, 96L * 1024 * 1024);
        Assert.Equal("byte_budget", page.TruncatedBy);
        Assert.Equal(page.ReturnedResults, page.NextResultOffset);
        GrepMatchBlock block = Assert.Single(page.Blocks!);
        Assert.Equal(Enumerable.Range(1, page.ReturnedResults!.Value).Select(i => (long)i),
            block.MatchLines.Select(hit => hit.LineNumber));
        Assert.Equal(context > 0, block.ContextTruncated);

        GrepOutput next = await service.SearchAsync(request with { ResultOffset = page.NextResultOffset!.Value }, token);
        Assert.Equal(page.ReturnedResults + 1L, next.Blocks![0].MatchLines[0].LineNumber);
    }

    [Fact]
    public async Task Demoted_match_can_fit_as_unmarked_context_without_being_skipped_next_page()
    {
        const string file = Root + @"\lines.txt";
        TestFileSystemPlatform fs = new() { Attributes = FileAttributes.Directory };

        async Task<GrepOutput> Run(int padding, int offset)
        {
            TestRipgrepRunner runner = new()
            {
                Records = Enumerable.Range(1, 8)
                    .Select(i => Match(file, i, "x" + new string('a', padding / 8 + (i <= padding % 8 ? 1 : 0))))
                    .Append(Match(Root + @"\next.txt", 1, "x"))
                    .ToArray(),
            };
            GrepService service = new(fs, new(fs), runner);
            return await service.SearchAsync(new(Root, "x", PatternKind.Literal,
                ContextLines: 1, ResultOffset: offset, MaxResults: 8), TestContext.Current.CancellationToken);
        }

        int size = ToolResultFactory.GetCanonicalByteCount(await Run(0, 0), ToolJsonContext.Default.GrepOutput);
        int padding = ToolBudgets.CanonicalResultBytes - size + 1;
        GrepOutput page = await Run(padding, 0);
        GrepMatchBlock block = Assert.Single(page.Blocks!);
        Assert.Equal(7, page.ReturnedResults);
        Assert.Equal(7, page.NextResultOffset);
        Assert.Equal(8, block.EndLine);
        Assert.Equal(7, block.MatchLines[^1].LineNumber);
        Assert.False(block.ContextTruncated);
        GrepOutput next = await Run(padding, page.NextResultOffset!.Value);
        Assert.Equal(8, next.Blocks![0].MatchLines[0].LineNumber);
    }

    [Fact]
    public async Task Splitting_many_bridges_does_not_repeatedly_serialize_long_paths()
    {
        string path = Root + @"\" + string.Join('\\', Enumerable.Repeat(new string('p', 199), 40)) + @"\lines.txt";
        TestFileSystemPlatform fs = new() { Attributes = FileAttributes.Directory };
        TestRipgrepRunner runner = new()
        {
            Records = Enumerable.Range(1, 1203).Select(i => i % 2 == 0
                ? Match(path, i, "x")
                : Context(path, i, "")).ToArray(),
        };
        GrepService grep = new(fs, new(fs), runner);
        CancellationToken token = TestContext.Current.CancellationToken;
        long before = GC.GetAllocatedBytesForCurrentThread();
        GrepOutput page = await grep.SearchAsync(new(Root, "x", PatternKind.Literal,
            ContextLines: 1, MaxResults: 1000), token);
        AssertBounded(before);

        Assert.Equal("byte_budget", page.TruncatedBy);
        Assert.Equal(page.ReturnedResults, page.NextResultOffset);
        Assert.Equal(Enumerable.Range(1, page.ReturnedResults!.Value).Select(i => 2L * i),
            page.Blocks!.SelectMany(b => b.MatchLines).Select(m => m.LineNumber));
    }

    [Fact]
    public async Task Context_pruned_while_reading_cannot_displace_selected_matches()
    {
        const string file = Root + @"\pressure.txt";
        const int windows = 14;
        const int width = 2 * ToolBudgets.GrepContextLinesMaximum + 1;
        string text = new('a', ToolBudgets.LineExcerptBytes);
        TestFileSystemPlatform fs = new() { Attributes = FileAttributes.Directory };
        // 560 optional lines exceed the accumulator's 2 MiB retention cap.
        TestRipgrepRunner runner = new()
        {
            Records = Enumerable.Range(1, windows * width).Select(i => i % width == 21
                ? Match(file, i, "x")
                : Context(file, i, text)).ToArray(),
        };
        GrepService grep = new(fs, new(fs), runner);
        GrepOutput page = await grep.SearchAsync(
            new(Root, "x", PatternKind.Literal, ContextLines: 20), TestContext.Current.CancellationToken);
        Assert.Equal(windows, page.ReturnedResults);
        Assert.False(page.HasMore);
        Assert.Null(page.TruncatedBy);
        Assert.Equal(Enumerable.Range(0, windows).Select(i => 21L + i * width),
            page.Blocks!.SelectMany(block => block.MatchLines).Select(hit => hit.LineNumber));
        Assert.All(page.Blocks!, block => Assert.True(block.ContextTruncated));
        Assert.True(ToolResultFactory.GetCanonicalByteCount(page, ToolJsonContext.Default.GrepOutput)
            <= ToolBudgets.CanonicalResultBytes);
    }

    [Fact]
    public async Task Context_loss_is_reported_per_final_block()
    {
        GrepOutput page = await SearchNineLines(Root + @"\lines.txt", 4096);
        Assert.Equal(3, page.ReturnedResults);
        Assert.Collection(page.Blocks!, first =>
        {
            Assert.Equal(1, first.StartLine);
            Assert.Equal(6, first.EndLine);
            Assert.Equal(new long[] { 2, 5 }, first.MatchLines.Select(line => line.LineNumber));
            Assert.False(first.ContextTruncated);
        }, second =>
        {
            Assert.Equal(8, second.StartLine);
            Assert.Equal(8, second.EndLine);
            Assert.True(second.ContextTruncated);
        });
    }

    [Fact]
    public async Task Removing_a_bridge_can_cost_more_than_keeping_it()
    {
        // Removing line 9 fits. Also removing 7 would require repeating the
        // 8 KiB path, which takes the result over budget again.
        string path = Root + @"\" + string.Join('\\', Enumerable.Repeat(new string('p', 199), 40)) + @"\lines.txt";
        GrepOutput page = await SearchNineLines(path, 2800);
        GrepMatchBlock block = Assert.Single(page.Blocks!);
        Assert.Equal(3, page.ReturnedResults);
        Assert.Null(page.NextResultOffset);
        Assert.True(block.ContextTruncated);
        Assert.Equal(1, block.StartLine);
        Assert.Equal(8, block.EndLine);
        Assert.Contains("L7: ", block.Content, StringComparison.Ordinal);
    }

    private static async Task<GrepOutput> SearchNineLines(string path, int width)
    {
        TestFileSystemPlatform fs = new() { Attributes = FileAttributes.Directory };
        TestRipgrepRunner runner = new()
        {
            Records = Enumerable.Range(1, 9).Select(i => i % 3 == 2
                ? Match(path, i, "x" + new string('a', width - 1))
                : Context(path, i, new string('a', width))).ToArray(),
        };
        GrepService grep = new(fs, new(fs), runner);
        return await grep.SearchAsync(
            new(Root, "x", PatternKind.Literal, ContextLines: 1), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Large_path_pages_preserve_order_and_limit_allocations(bool partial)
    {
        string[] paths = Paths(2001);
        TestFileSystemPlatform fs = DirectoryWith(paths, partial);
        ListDirectoryService list = new(fs);
        GlobService glob = new(fs, new(fs), new TestRipgrepRunner
        {
            Records = paths.Select(Encoding.UTF8.GetBytes).ToArray(),
            OversizedRecord = partial,
        });
        GlobRequest request = new(Root, ["**"], ResultOffset: 1, MaxResults: 2000);
        CancellationToken token = TestContext.Current.CancellationToken;

        long before = GC.GetAllocatedBytesForCurrentThread();
        ListDirectoryOutput directory = list.List(new(Root, 1, 2000), token);
        GlobOutput files = await glob.FindAsync(request, token);
        AssertBounded(before);

        Assert.Equal(partial ? ToolStatus.Partial : ToolStatus.Success, directory.Status);
        Assert.Equal(directory.Status, files.Status);
        Assert.Equal("byte_budget", directory.TruncatedBy);
        Assert.Equal("byte_budget", files.TruncatedBy);
        Assert.Equal(paths.Skip(1).Take(directory.ReturnedEntries!.Value), directory.Entries!.Select(e => e.Path));
        Assert.Equal(paths.Skip(1).Take(files.ReturnedResults!.Value), files.Paths);
        Assert.Equal(partial ? null : directory.ReturnedEntries + 1, directory.NextResultOffset);
        Assert.Equal(partial ? null : files.ReturnedResults + 1, files.NextResultOffset);
        Assert.Equal(partial ? null : (int?)paths.Length, directory.TotalEntries);
        Assert.Equal(partial ? null : (long?)paths.Length, files.TotalResults);
        Assert.Equal(partial ? (bool?)null : true, files.HasMore);
        Assert.Equal(files.HasMore, directory.HasMore);
    }

    [Theory]
    [InlineData(GrepOutputMode.FilesWithMatches, false)]
    [InlineData(GrepOutputMode.FilesWithMatches, true)]
    [InlineData(GrepOutputMode.Count, false)]
    [InlineData(GrepOutputMode.Count, true)]
    public async Task Large_file_results_keep_complete_records_and_exact_or_unknown_totals(
        GrepOutputMode mode, bool partial)
    {
        string[] paths = Paths(1001);
        TestFileSystemPlatform fs = new() { Attributes = FileAttributes.Directory };
        TestRipgrepRunner runner = new()
        {
            Records = paths.SelectMany(path => new[]
            {
                Match(path, 1, "x"),
                JsonSerializer.SerializeToUtf8Bytes(new
                {
                    type = "end",
                    data = new { path = new { text = path }, stats = new { matched_lines = 1, matches = 1 } },
                }),
            }).ToArray(),
            OversizedRecord = partial,
        };
        GrepService service = new(fs, new(fs), runner);
        GrepRequest request = new(Root, "x", PatternKind.Literal, OutputMode: mode, ResultOffset: 1, MaxResults: 1000);
        CancellationToken token = TestContext.Current.CancellationToken;

        long before = GC.GetAllocatedBytesForCurrentThread();
        GrepOutput result = await service.SearchAsync(request, token);
        AssertBounded(before);

        Assert.Equal(partial ? ToolStatus.Partial : ToolStatus.Success, result.Status);
        Assert.Equal("byte_budget", result.TruncatedBy);
        Assert.Equal(paths.Skip(1).Take(result.ReturnedResults!.Value),
            result.Paths ?? result.Counts!.Select(count => count.Path));
        Assert.Equal(partial ? null : result.ReturnedResults + 1, result.NextResultOffset);
        Assert.Equal(partial ? null : (long?)paths.Length, result.TotalResults);
        Assert.Equal(partial ? (bool?)null : true, result.HasMore);
        Assert.Equal(!partial && mode == GrepOutputMode.Count ? new GrepTotals(1001, 1001, 1001) : null, result.Totals);
    }

    [Fact]
    public void Prefix_search_counts_json_escaping_and_the_final_continuation_fields()
    {
        List<string> paths = Paths(300).ToList();
        GlobOutput Build(IReadOnlyList<string> page, bool cut) => new()
        {
            Status = ToolStatus.Success,
            Paths = page,
            HasMore = cut,
            ReturnedResults = page.Count,
            TotalResults = paths.Count,
            NextResultOffset = cut ? page.Count : null,
            TruncatedBy = cut ? "byte_budget" : null,
        };
        var json = ToolJsonContext.Default.GlobOutput;
        GlobOutput result = OutputBudget.FitPage(paths, path => path, Build, json, TestContext.Current.CancellationToken);
        int returned = result.ReturnedResults!.Value;
        Assert.InRange(returned, 1, paths.Count - 1);
        Assert.True(ToolResultFactory.GetCanonicalByteCount(result, json) <= ToolBudgets.CanonicalResultBytes);
        Assert.True(ToolResultFactory.GetCanonicalByteCount(Build(paths.GetRange(0, returned + 1), true), json)
            > ToolBudgets.CanonicalResultBytes);
    }

    [Fact]
    public void Cancellation_during_prefix_search_stops_before_another_candidate()
    {
        using CancellationTokenSource cancelled = new();
        int probes = 0;
        GlobOutput Build(IReadOnlyList<string> paths, bool cut)
        {
            if (cut)
            {
                probes++;
                cancelled.Cancel();
            }

            return new GlobOutput { Status = ToolStatus.Success, Paths = paths };
        }

        Assert.Throws<OperationCanceledException>(() => OutputBudget.FitPage(
            Paths(500).ToList(), path => path, Build, ToolJsonContext.Default.GlobOutput, cancelled.Token));
        Assert.Equal(1, probes);
    }

    [Fact]
    public void Cancellation_after_directory_scan_stops_page_processing()
    {
        using CancellationTokenSource cancelled = new();
        IEnumerable<FileSystemEntrySnapshot> Scan()
        {
            yield return new("a.txt", Root + @"\a.txt", DirectoryEntryKind.File);
            cancelled.Cancel();
        }

        TestFileSystemPlatform fs = new() { Attributes = FileAttributes.Directory, Entries = Scan() };
        Assert.Throws<OperationCanceledException>(() =>
            new ListDirectoryService(fs).List(new(Root), cancelled.Token));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(GrepOutputMode.FilesWithMatches)]
    [InlineData(GrepOutputMode.Count)]
    [InlineData(GrepOutputMode.Matches)]
    public async Task Cancellation_after_rg_stops_before_result_construction(GrepOutputMode? mode)
    {
        using CancellationTokenSource cancelled = new();
        TestFileSystemPlatform fs = new() { Attributes = FileAttributes.Directory };
        TestRipgrepRunner runner = new() { BeforeReturn = cancelled.Cancel };
        if (mode is null)
        {
            GlobService glob = new(fs, new(fs), runner);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await glob.FindAsync(new(Root, ["**"]), cancelled.Token));
        }
        else
        {
            GrepService grep = new(fs, new(fs), runner);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await grep.SearchAsync(new(Root, "x", PatternKind.Literal, OutputMode: mode.Value), cancelled.Token));
        }
    }

    private static byte[] Context(string path, int number, string text) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        type = "context",
        data = new { path = new { text = path }, line_number = number, lines = new { text } },
    });

    private static byte[] Match(string path, int number, string text) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        type = "match",
        data = new { path = new { text = path }, line_number = number, lines = new { text },
            submatches = new[] { new { start = 0, end = 1 } } },
    });

    private static TestFileSystemPlatform DirectoryWith(string[] paths, bool partial) => new()
    {
        Attributes = FileAttributes.Directory,
        DirectoryStampAfter = new(DateTime.UnixEpoch, partial ? DateTime.UnixEpoch.AddMinutes(1) : DateTime.UnixEpoch),
        Entries = paths.Reverse().Select(p => new FileSystemEntrySnapshot(Path.GetFileName(p), p, DirectoryEntryKind.File)),
    };

    private static string[] Paths(int size) => Enumerable.Range(0, size)
        .Select(i => $@"{Root}\{i:D4}-路径-🍋-{new string('x', 110)}.txt").ToArray();

    private static void AssertBounded(long before)
    {
        // Fake enumeration and rg both complete synchronously on this thread.
        // Leave ample headroom for serialization and test-host overhead.
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(bytes, 1, 40L * 1024 * 1024);
    }
}

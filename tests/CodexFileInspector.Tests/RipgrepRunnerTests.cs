using System.Diagnostics;
using System.Runtime.InteropServices;
using CodexFileInspector.Contracts;
using CodexFileInspector.Globbing;
using CodexFileInspector.Platform;
using CodexFileInspector.Platform.Windows;
using CodexFileInspector.Ripgrep;
using CodexFileInspector.Searching;
using Xunit;

namespace CodexFileInspector.Tests;

public sealed class RipgrepRunnerTests
{
    [Fact]
    public async Task Callback_can_stop_the_job_after_one_raw_record()
    {
        using TestWorkspace workspace = new();
        File.WriteAllText(workspace.PathFor("a.txt"), "a");
        File.WriteAllText(workspace.PathFor("b.txt"), "b");
        RipgrepRunner runner = new(new WindowsJobProcessPlatform());
        RipgrepRunRequest request = new(
            ["--no-config", "--files", "--null", "--", workspace.Root],
            workspace.Root,
            0,
            ToolBudgets.PathRecordBytes);

        RipgrepRunResult result = await runner.RunAsync(
            request,
            _ => false,
            CancellationToken.None);

        Assert.True(result.StoppedEarly);
        Assert.Equal(1, result.RecordsRead);
        Assert.False(result.OversizedRecord);
    }

    [Fact]
    public async Task Raw_record_limit_is_enforced_before_unbounded_decoding()
    {
        RipgrepRunner runner = new(new WindowsJobProcessPlatform());
        RipgrepRunRequest request = new(
            ["--no-config", "--version"],
            AppContext.BaseDirectory,
            (byte)'\n',
            MaximumRecordBytes: 4);

        RipgrepRunResult result = await runner.RunAsync(
            request,
            _ => true,
            CancellationToken.None);

        Assert.True(result.StoppedEarly);
        Assert.True(result.OversizedRecord);
        Assert.Equal(0, result.RecordsRead);
    }

    [Fact]
    public void Invocation_is_explicit_deterministic_and_never_follows_links()
    {
        using TestWorkspace workspace = new();
        Directory.CreateDirectory(workspace.PathFor(".git"));
        WindowsFileSystemPlatform platform = new();
        RipgrepInvocationBuilder builder = new(platform);
        GlobRequest request = new(
            workspace.Root,
            ["**/*.cs"],
            ["**/obj/**"],
            IncludeHidden: true,
            RespectIgnoreFiles: true);

        RipgrepRunRequest invocation = builder.BuildGlob(request);

        Assert.Contains("--no-config", invocation.Arguments);
        Assert.Contains("--no-ignore-global", invocation.Arguments);
        Assert.Contains("--no-mmap", invocation.Arguments);
        Assert.Contains("--sort", invocation.Arguments);
        Assert.Contains("--hidden", invocation.Arguments);
        Assert.Contains("--no-require-git", invocation.Arguments);
        Assert.DoesNotContain("--no-ignore", invocation.Arguments);
        Assert.DoesNotContain("--no-ignore-parent", invocation.Arguments);
        Assert.DoesNotContain("--follow", invocation.Arguments);
        Assert.Equal(workspace.Root, invocation.Arguments[^1]);
        Assert.Equal(workspace.Root, invocation.WorkingDirectory);
    }

    [Fact]
    public async Task Pre_cancelled_request_does_not_start_a_process()
    {
        NeverStartProcessPlatform platform = new();
        RipgrepRunner runner = new(platform);
        RipgrepRunRequest request = new(
            ["--no-config", "--version"], AppContext.BaseDirectory, (byte)'\n', ToolBudgets.RipgrepEventBytes);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await runner.RunAsync(request, _ => true, cancellation.Token));
        Assert.False(platform.Started);
    }

    [Fact]
    public async Task Host_cancellation_terminates_the_job_and_propagates()
    {
        using TestWorkspace workspace = new();
        File.WriteAllText(workspace.PathFor("value.txt"), string.Concat(Enumerable.Repeat("MATCH\n", 100_000)));
        using ObservedPlatform platform = new();
        RipgrepRunner runner = new(platform);
        RipgrepRunRequest request = new(
            ["--no-config", "--json", "--fixed-strings", "--regexp", "MATCH", "--", workspace.Root],
            workspace.Root,
            (byte)'\n',
            ToolBudgets.RipgrepEventBytes);
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(15));
        int receivedRecords = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await runner.RunAsync(request, _ =>
            {
                receivedRecords++;
                cancellation.Cancel();
                return true;
            }, cancellation.Token));
        Assert.True(receivedRecords > 0);
        Assert.True(platform.Observer.WaitForExit(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Returning_the_first_page_already_releases_the_search_process(bool glob)
    {
        using TestWorkspace workspace = new();
        using ObservedPlatform platform = new();
        WindowsFileSystemPlatform files = new();
        RipgrepRunner runner = new(platform);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        // Supply more records than the stdout pipe can buffer before the first read.
        if (glob)
        {
            for (int i = 0; i < 200; i++)
            {
                File.WriteAllText(workspace.PathFor($"item{i}.txt"), "x");
            }
            GlobService service = new(files, new(files), runner);
            GlobOutput result = await service.FindAsync(new(workspace.Root, ["*.txt"], MaxResults: 1), timeout.Token);
            Assert.True(result.HasMore);
            Assert.Equal(1, result.ReturnedResults);
        }
        else
        {
            File.WriteAllText(workspace.PathFor("value.txt"), string.Concat(Enumerable.Repeat("MATCH\n", 100_000)));
            GrepService service = new(files, new(files), runner);
            GrepOutput result = await service.SearchAsync(
                new(workspace.Root, "MATCH", PatternKind.Literal, MaxResults: 1), timeout.Token);
            Assert.True(result.HasMore);
            Assert.Equal(1, result.ReturnedResults);
        }

        Assert.True(platform.Observer.WaitForExit(0));
    }

    private sealed class ObservedPlatform : IProcessPlatform, IDisposable
    {
        private Process? _observer;

        public Process Observer => _observer ?? throw new InvalidOperationException("No ripgrep process observed.");

        public IRunningProcess Start(ProcessStartRequest request) =>
            new WindowsJobProcessPlatform((job, process) =>
            {
                // Capture an independent handle before the runner can cancel rg.
                _observer = Process.GetProcessById(process.Id);
                _ = _observer.Handle;
                return NativeMethods.AssignProcessToJobObject(job, process.SafeHandle)
                    ? 0 : Marshal.GetLastPInvokeError();
            }).Start(request);

        public void Dispose() => _observer?.Dispose();
    }

    private sealed class NeverStartProcessPlatform : IProcessPlatform
    {
        public bool Started { get; private set; }

        public IRunningProcess Start(ProcessStartRequest request)
        {
            Started = true;
            throw new InvalidOperationException("An already-cancelled request must not start a process.");
        }
    }
}

using CodexFileInspector.Platform;
using CodexFileInspector.Ripgrep;
using Xunit;

namespace CodexFileInspector.Tests;

public sealed class RipgrepCleanupTests
{
    [Theory]
    [InlineData("handler")]
    [InlineData("cancel")]
    [InlineData("pagination")]
    public async Task Failed_termination_releases_the_job_before_waiting_for_stderr(string failure)
    {
        using CancellationTokenSource cancelled = new();
        FailingProcess process = new();
        RipgrepRunner runner = new(new FakePlatform(process));
        RipgrepRunRequest request = new(["--no-config", "--version"], @"C:\fixture", (byte)'\n', 1024);
        InvalidDataException parseFailure = new("Invalid record.");
        bool Handle(ReadOnlySpan<byte> _)
        {
            if (failure == "handler")
            {
                throw parseFailure;
            }

            if (failure == "cancel")
            {
                cancelled.Cancel();
                cancelled.Token.ThrowIfCancellationRequested();
            }

            return false;
        }

        Task<RipgrepRunResult> run = runner.RunAsync(request, Handle, cancelled.Token).AsTask();
        try
        {
            // A stuck child holds stderr open while its unread stdout pipe is
            // full. Only disposal (the kill-on-close fallback) releases it.
            await process.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            process.ErrorPipe.Release();
        }

        Exception? thrown = await Record.ExceptionAsync(async () => await run);
        if (failure == "cancel")
        {
            Assert.Equal(cancelled.Token, Assert.IsType<OperationCanceledException>(thrown).CancellationToken);
        }
        else
        {
            Assert.Same(failure == "handler" ? parseFailure : process.TerminationError, thrown);
        }
        Assert.True(process.ErrorPipe.Started);
        Assert.True(process.ErrorPipe.Finished);
        Assert.Equal(1, process.Disposals);
        Assert.Equal(1, process.TerminationAttempts);
    }

    private sealed class FakePlatform(IRunningProcess process) : IProcessPlatform
    {
        public IRunningProcess Start(ProcessStartRequest request) => process;
    }

    private sealed class FailingProcess : IRunningProcess
    {
        public int Id => 1;
        public int? CompletedExitCode => null;
        public StreamReader StandardOutput { get; } = new(new MemoryStream("row\n"u8.ToArray()));
        public StreamReader StandardError { get; }
        public BlockedErrorStream ErrorPipe { get; } = new();
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IOException TerminationError { get; } = new("Cannot terminate the job.");
        public int TerminationAttempts { get; private set; }
        public int Disposals { get; private set; }

        public FailingProcess() => StandardError = new StreamReader(ErrorPipe);

        public ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Cannot wait for a live process before disposal.");

        public ValueTask TerminateAsync(CancellationToken cancellationToken)
        {
            TerminationAttempts++;
            throw TerminationError;
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            ErrorPipe.Release();
            Disposed.TrySetResult();
            StandardOutput.Dispose();
            StandardError.Dispose();
            // A secondary failure must not replace the cause of the aborted call.
            throw new IOException("Secondary cleanup failure.");
        }
    }

    private sealed class BlockedErrorStream : MemoryStream
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Started { get; private set; }
        public bool Finished { get; private set; }
        public void Release() => _closed.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started = true;
            await _closed.Task;
            Finished = true;
            return 0;
        }
    }
}

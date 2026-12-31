using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodexFileInspector.Platform.Windows;

// Process.HasExited and Process.WaitForExitAsync can observe an exit code
// before Windows signals the process object and releases its working directory.
internal sealed class ProcessExitSignal : WaitHandle
{
    private ProcessExitSignal(SafeProcessHandle process)
    {
        // Give the registered wait its own non-inheritable, wait-only handle to
        // the original process object. No PID lookup or borrowed raw handle.
        nint self = NativeMethods.GetCurrentProcess();
        if (!NativeMethods.DuplicateHandle(self, process, self, out SafeWaitHandle handle,
            NativeMethods.Synchronize, inheritHandle: false, options: 0))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not watch the ripgrep process.");
        }
        SafeWaitHandle = handle;
    }

    internal static async Task<int> WaitAsync(Process process)
    {
        using ProcessExitSignal signal = new(process.SafeHandle);
        if (!signal.WaitOne(0))
        {
            TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            RegisteredWaitHandle registration = ThreadPool.RegisterWaitForSingleObject(
                signal, static (state, _) => ((TaskCompletionSource)state!).SetResult(),
                ready, Timeout.Infinite, executeOnlyOnce: true);
            try
            {
                await ready.Task.ConfigureAwait(false);
            }
            finally
            {
                registration.Unregister(null);
            }
        }
        return process.ExitCode;
    }
}

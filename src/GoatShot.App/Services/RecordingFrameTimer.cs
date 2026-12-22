using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GoatShot.App.Services;

// A per-recording waitable timer avoids changing system timer resolution or spinning
// a CPU core between frames. Older Windows builds can fall back to a timed wait.
internal sealed class RecordingFrameTimer : WaitHandle
{
    private const uint HighResolution = 2;
    private const uint SynchronizeAndModify = 0x00100002;
    private readonly CancellationToken _token;
    private readonly WaitHandle[] _waits;

    public RecordingFrameTimer(CancellationToken token)
    {
        _token = token;
        SafeWaitHandle = CreateWaitableTimerExW(IntPtr.Zero, null, HighResolution, SynchronizeAndModify);
        _waits = [this, token.WaitHandle];
    }

    public void Wait(TimeSpan delay)
    {
        _token.ThrowIfCancellationRequested();
        if (delay <= TimeSpan.Zero) return;
        long relativeDueTime = -delay.Ticks;
        if (!SafeWaitHandle.IsInvalid && SetWaitableTimer(SafeWaitHandle, ref relativeDueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
            WaitAny(_waits);
        else
            _token.WaitHandle.WaitOne((int)Math.Ceiling(delay.TotalMilliseconds));
        _token.ThrowIfCancellationRequested();
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime, int period,
        IntPtr completionRoutine, IntPtr argument, bool resume);
}

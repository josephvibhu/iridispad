using System.Runtime.InteropServices;

namespace PadSync.Hub.Services;

/// <summary>
/// Manages Windows multimedia 1ms timer precision (timeBeginPeriod(1) / timeEndPeriod(1)),
/// inspired by DS4Windows. Automatically activates ONLY while mobile controllers are active
/// and cleanly releases back to Windows default when idle or on shutdown.
/// </summary>
public sealed class TimerResolutionService : IDisposable
{
    private readonly object _lock = new();
    private bool _highResActive;

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint uMilliseconds);

    public bool IsHighResolutionActive
    {
        get { lock (_lock) return _highResActive; }
    }

    public void SetActive(bool enable)
    {
        lock (_lock)
        {
            if (enable == _highResActive) return;
            try
            {
                if (enable)
                {
                    TimeBeginPeriod(1);
                    _highResActive = true;
                }
                else
                {
                    TimeEndPeriod(1);
                    _highResActive = false;
                }
            }
            catch { }
        }
    }

    public void Dispose()
    {
        SetActive(false);
    }
}

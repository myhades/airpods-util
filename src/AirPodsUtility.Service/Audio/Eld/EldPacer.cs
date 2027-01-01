using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AirPodsUtility.Service;

// Absolute QPC schedule. One high-resolution one-shot per AU, no spin loop.
// Thread registration and timer lifetime are confined to the active stream.
internal sealed class EldPacer : IDisposable
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attrs, string? name, uint flags, uint access);
    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long when, int period, nint callback, nint context, bool resume);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeWaitHandle timer, uint milliseconds);
    [DllImport("avrt.dll",CharSet=CharSet.Unicode)]
    private static extern nint AvSetMmThreadCharacteristicsW(string task, ref uint index);
    [DllImport("avrt.dll")]
    private static extern bool AvRevertMmThreadCharacteristics(nint handle);

    private readonly SafeWaitHandle _timer = CreateWaitableTimerExW(0,null,2,0x100002);
    private readonly nint _thread;
    public EldPacer()
    {
        uint index=0;
        _thread=AvSetMmThreadCharacteristicsW("Audio",ref index);
        Log.Debug("eld",$"precise timer={!_timer.IsInvalid}, MMCSS={_thread!=0}");
    }
    public void Wait(long deadline)
    {
        long left=deadline-Stopwatch.GetTimestamp();
        if(left<=0)return;
        long due=-Math.Max(1,left*10000000/Stopwatch.Frequency);
        if(!_timer.IsInvalid && SetWaitableTimer(_timer,ref due,0,0,0,false) &&
           WaitForSingleObject(_timer,100)==0) return;
        while(Stopwatch.GetTimestamp()<deadline)Thread.Sleep(1);
    }
    public void Dispose()
    {
        if(_thread!=0)AvRevertMmThreadCharacteristics(_thread);
        _timer.Dispose();
    }
}

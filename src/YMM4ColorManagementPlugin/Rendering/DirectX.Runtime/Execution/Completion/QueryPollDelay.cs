using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

#if YMM4_WRITER_STANDALONE
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Completion
#else
namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion
#endif
{
    /// <summary>次の完了照合まで CPU を譲ります。タイマー自体は GPU の完了を証明しません。</summary>
    internal ref struct QueryPollDelay
    {
        private const uint HighResolution = 2;
        private const uint SynchronizeAndModify = 0x00100002;
        private SafeWaitHandle? timer;
        private int spins;
        private bool timerUnavailable;

        internal void Pause(bool allowSleep = true)
        {
            if (spins < 6)
            {
                Thread.SpinWait(16 << spins++);
                return;
            }

            // Sleep(1) がシステムの時計周期まで延びる環境でも、ほかの処理のタイマー分解能を変更しない。
            // 負の値は現在からの相対時間。100 ns 単位で 0.4 ms を指定する。
            if (!timerUnavailable)
            {
                timer ??= CreateWaitableTimerExW(0, 0, HighResolution, SynchronizeAndModify);
                long due = -4000;
                if (!timer.IsInvalid && SetWaitableTimer(timer, in due, 0, 0, 0, 0) != 0 && WaitForSingleObject(timer, 1) != uint.MaxValue)
                {
                    return;
                }
                timerUnavailable = true;
            }

            // 描画ロックを保持し得る色変換では、粗い時計周期まで待たずに再照合する。
            if (allowSleep)
            {
                Thread.Sleep(1);
            }
            else
            {
                Thread.Yield();
            }
        }

        public readonly void Dispose() => timer?.Dispose();

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int SetWaitableTimer(SafeWaitHandle timer, in long dueTime, int period, nint routine, nint argument, int resume);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint WaitForSingleObject(SafeWaitHandle timer, uint milliseconds);
    }
}

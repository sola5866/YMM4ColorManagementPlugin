// 復号ワーカーの待機や停止を試験で制御するための差し込み口を提供する。
namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session
{
    internal static class FfmpegDecodeTestHooks
    {
        private static long workerStopTimeoutTicks = TimeSpan.FromSeconds(5).Ticks;
        private static Action<CancellationToken>? beforeNativeRead;
        private static Action? beforeWorkerStart;
        private static Action? afterRequestQueued;
        private static Action? beforeSoftwareReopen;
        private static Func<int?>? seekOverride;
        private static Func<bool, int?>? sendOverride;
        private static Func<int?>? receiveOverride;
        private static Action<nint, CancellationToken>? beforeGpuSurfaceCopy;

        internal static TimeSpan WorkerStopTimeout =>
            TimeSpan.FromTicks(Volatile.Read(ref workerStopTimeoutTicks));
        internal static Action<CancellationToken>? BeforeNativeRead => Volatile.Read(ref beforeNativeRead);
        internal static Action? BeforeWorkerStart => Volatile.Read(ref beforeWorkerStart);
        internal static Action? AfterRequestQueued => Volatile.Read(ref afterRequestQueued);
        internal static Action? BeforeSoftwareReopen => Volatile.Read(ref beforeSoftwareReopen);
        internal static Func<int?>? SeekOverride => Volatile.Read(ref seekOverride);
        internal static Func<bool, int?>? SendOverride => Volatile.Read(ref sendOverride);
        internal static Func<int?>? ReceiveOverride => Volatile.Read(ref receiveOverride);
        internal static Action<nint, CancellationToken>? BeforeGpuSurfaceCopy =>
            Volatile.Read(ref beforeGpuSurfaceCopy);

        internal static void SetBeforeNativeRead(Action<CancellationToken>? value) =>
            Volatile.Write(ref beforeNativeRead, value);
        internal static void SetBeforeWorkerStart(Action? value) =>
            Volatile.Write(ref beforeWorkerStart, value);
        internal static void SetAfterRequestQueued(Action? value) =>
            Volatile.Write(ref afterRequestQueued, value);
        internal static void SetBeforeSoftwareReopen(Action? value) =>
            Volatile.Write(ref beforeSoftwareReopen, value);
        internal static void SetWorkerStopTimeout(TimeSpan value) =>
            Volatile.Write(ref workerStopTimeoutTicks, value.Ticks);
        internal static void SetSeekOverride(Func<int?>? value) => Volatile.Write(ref seekOverride, value);
        internal static void SetSendOverride(Func<bool, int?>? value) => Volatile.Write(ref sendOverride, value);
        internal static void SetReceiveOverride(Func<int?>? value) => Volatile.Write(ref receiveOverride, value);
        internal static void SetBeforeGpuSurfaceCopy(Action<nint, CancellationToken>? value) =>
            Volatile.Write(ref beforeGpuSurfaceCopy, value);
    }
}

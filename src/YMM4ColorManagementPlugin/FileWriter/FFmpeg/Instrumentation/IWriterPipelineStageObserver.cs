using System.Diagnostics;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Instrumentation
{
    /// <summary>入力からパイプ送信まで、同じ連番のフレームにだけ使う計測口です。</summary>
    internal interface IWriterPipelineStageObserver
    {
        bool MeasureGpuTime { get; }
        void SetGpuIdentity(long declaredLuid, string? description, int vendorId, int deviceId, long? actualLuid);
        void SetSlot(int index);
        WriterStageScope Measure(WriterStage stage, int bytes = 0, int queueDepth = -1, double? gpuMilliseconds = null);
    }

    internal enum WriterStage
    {
        Preflight,
        Upload,
        Initialize,
        QueueWait,
        HandoffWait,
        HandoffCopy,
        HandoffGpuWait,
        OutputWait,
        Color,
        Resize,
        PackSubmit,
        PackGpu,
        GpuWait,
        Map,
        CpuCopy,
        EncoderStart,
        PipeWrite,
        NativeWait,
        NativeSend,
        NativeFlush,
        AudioWrite,
        Drain,
        AudioFlush,
        FinalizeVideo,
        Hdr,
        Mux,
        Commit,
        Cleanup,
    }

    /// <summary>開始時刻を区間ごとに保持し、別のフレームや入れ子の計測と混同しないようにします。</summary>
    internal readonly struct WriterStageScope(WriterPipelineMetrics owner, long sequence, int slot,
        WriterStage stage, int bytes, int queueDepth, double? gpuMilliseconds = null) : IDisposable
    {
        private readonly long start = Stopwatch.GetTimestamp();

        public void Dispose() => owner.Record(sequence, slot, stage, start, Stopwatch.GetTimestamp(), bytes, queueDepth, gpuMilliseconds);
    }
}

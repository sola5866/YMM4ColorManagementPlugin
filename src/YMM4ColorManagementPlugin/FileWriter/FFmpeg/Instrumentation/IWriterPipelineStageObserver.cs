namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Instrumentation
{
    /// <summary>フレーム単位で借用する監視先です。実装は書き出しの結果や進行を変えないようにします。</summary>
    internal interface IWriterPipelineStageObserver
    {
        void SetGpuIdentity(long declaredLuid, string? description, int vendorId, int deviceId, long? actualLuid);
        void SetWriterHandoff(string value);
        void SetOutputProcessing(string value);
        void MarkResourceAcquireStart();
        void MarkResourceAcquireEnd();
        void MarkCopyStart();
        void MarkCopyEnd();
        void MarkMapStart();
        void MarkMapEnd();
        void MarkCpuCopyStart();
        void MarkCpuCopyEnd();
        void MarkColorTransformStart();
        void MarkColorTransformEnd();
        void MarkResizeStart();
        void MarkResizeEnd();
        void MarkPackStart();
        void MarkPackEnd();
        void MarkGpuOutputSubmitEnd();
        void MarkGpuOutputComplete();
    }
}

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing
{
    /// <summary>使用できない GPU 経路を、ジョブが最初のフレームを送る前に拒否します。</summary>
    internal static class WriterOutputPipelineSelection
    {
        internal static void Resolve(bool gpuOutputSupported,
            string? unsupportedStage = null, string? unsupportedReasonCode = null)
        {
            if (unsupportedReasonCode == "unrepresentable-sdr-white")
            {
                throw new NotSupportedException("unrepresentable-sdr-white: The saved Writer white is below the GPU arithmetic capability.");
            }

            if (!gpuOutputSupported)
            {
                throw new NotSupportedException($"{unsupportedReasonCode ?? "gpu-output-plan-unsupported"}: GPU output plan rejected at {unsupportedStage ?? "planning"}.");
            }
        }
    }
}

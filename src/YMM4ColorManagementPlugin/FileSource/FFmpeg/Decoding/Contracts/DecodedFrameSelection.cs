using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan;

// 時刻に対して選ばれた復号フレームとその所有権を表す。
namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts
{
    // 選択した表示フレーム一枚を保持する。GPU テクスチャは利用者がこの結果を破棄するまで有効。
    // CPU の画素は独立したスナップショットで、返却が必要な資源を持たない。
    internal sealed class DecodedFrameSelection : IDisposable
    {
        private IDecodedGpuInput? gpuInput;
        private FfmpegVulkanFrame? vulkanInput;

        private DecodedFrameSelection(DecodedFrame? cpuFrame, IDecodedGpuInput? gpuInput,
            DecodedStorageDescriptor storage, DecodedSourceColorEvidence colorEvidence,
            DecodedFrameTiming timing, int presentationIndex, FfmpegVulkanFrame? vulkanInput = null)
        {
            CpuFrame = cpuFrame;
            this.gpuInput = gpuInput;
            this.vulkanInput = vulkanInput;
            Storage = storage;
            ColorEvidence = colorEvidence;
            Timing = timing;
            PresentationIndex = presentationIndex;
        }

        internal DecodedFrame? CpuFrame
        {
            get;
        }
        internal IDecodedGpuInput? GpuInput => Volatile.Read(ref gpuInput);
        internal FfmpegVulkanFrame? VulkanInput => Volatile.Read(ref vulkanInput);
        internal DecodedStorageDescriptor Storage
        {
            get;
        }
        internal DecodedSourceColorEvidence ColorEvidence
        {
            get;
        }
        internal DecodedFrameTiming Timing
        {
            get;
        }
        internal int PresentationIndex
        {
            get;
        }

        internal static DecodedFrameSelection FromCpu(DecodedFrame frame) =>
            new(frame, null, frame.Storage, frame.ColorEvidence, frame.Timing, frame.PresentationIndex);

        internal static DecodedFrameSelection TakingGpu(IDecodedGpuInput input,
            DecodedStorageDescriptor storage, DecodedSourceColorEvidence colorEvidence,
            DecodedFrameTiming timing, int presentationIndex) =>
            new(null, input, storage, colorEvidence, timing, presentationIndex);

        internal static DecodedFrameSelection TakingVulkan(FfmpegVulkanFrame input,
            DecodedStorageDescriptor storage, DecodedSourceColorEvidence colorEvidence,
            DecodedFrameTiming timing, int presentationIndex) =>
            new(null, null, storage, colorEvidence, timing, presentationIndex, input);

        public void Dispose()
        {
            try { Interlocked.Exchange(ref gpuInput, null)?.Dispose(); }
            finally { Interlocked.Exchange(ref vulkanInput, null)?.Dispose(); }
        }
    }
}

// 復号結果と実デバイスから利用できる動画入力経路を判定する。
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.D3D11;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Routing
{
    internal enum VideoInputCapabilityFailure
    {
        None = 0,
        UnsupportedStorage,
        UnsupportedBitDepth,
        UnsupportedChromaLocation,
        InvalidDimensions,
        UnsupportedRange,
        UnsupportedTransfer,
        UnsupportedColor,
        UnsupportedAlpha,
        UnsupportedCanonicalPlan,
        UnsupportedGpuInputLocation,
        RuntimeDeviceUnavailable,
        RuntimeDeviceMismatch,
        RuntimeProofRequired,
        PublicationUnavailable,
    }

    internal readonly record struct VideoInputCapabilityVerdict(
        bool Supported, VideoInputCapabilityFailure Failure)
    {
        internal static VideoInputCapabilityVerdict Yes => new(true, VideoInputCapabilityFailure.None);
        internal static VideoInputCapabilityVerdict No(VideoInputCapabilityFailure reason) => new(false, reason);
    }

    internal enum VideoInputGpuInputLocation
    {
        CpuPayload,
        GpuDecodedTexture,
    }

    internal sealed record VideoInputCapabilityAssessment(
        VideoInputCapabilityVerdict Input,
        VideoInputCapabilityVerdict GpuStatic,
        VideoInputCapabilityVerdict GpuRuntime,
        VideoInputCapabilityVerdict Publication,
        SourceRgbReconstructionPlan? Plan,
        VideoInputGpuInputLocation InputLocation = VideoInputGpuInputLocation.CpuPayload,
        D3D11SourceRgbReconstructionOptions? DecodedGpuOptions = null)
    {
        internal bool CanAdopt => Input.Supported && Publication.Supported && GpuStatic.Supported
            && (GpuRuntime.Supported || GpuRuntime.Failure == VideoInputCapabilityFailure.RuntimeProofRequired);

        // 最初の受け入れと後続の公開で、現在の復号フレームと経路の静的な対応条件を照合する。
        // デバイス上の資源を実際に使えるかどうかは、実行時に別途確認する。
        internal static VideoInputCapabilityAssessment EvaluateForDecodedFrame(
            DecodedStorageDescriptor storage,
            ResolvedSourceColor color,
            bool gpuRouteAvailable,
            VideoInputGpuInputLocation inputLocation = VideoInputGpuInputLocation.CpuPayload)
        {
            ArgumentNullException.ThrowIfNull(storage);
            ArgumentNullException.ThrowIfNull(color);
            if (!SourceRgbReconstructionPlanner.TryCreate(storage, color, out var plan, out var planFailure)
                || plan is null)
            {
                var storageFailure = SourceRgbReconstructionPlanner.ValidateStorage(storage);
                var input = storageFailure == CanonicalPlanFailure.None
                    ? VideoInputCapabilityVerdict.Yes
                    : VideoInputCapabilityVerdict.No(MapFailure(storageFailure, storage, color));
                var unsupported = VideoInputCapabilityVerdict.No(MapFailure(planFailure, storage, color));
                return new(input, unsupported, unsupported,
                    VideoInputCapabilityVerdict.No(VideoInputCapabilityFailure.PublicationUnavailable),
                    null, inputLocation);
            }

            return EvaluateForDecodedFrame(plan, gpuRouteAvailable, inputLocation);
        }

        internal static VideoInputCapabilityAssessment EvaluateForDecodedFrame(
            SourceRgbReconstructionPlan plan,
            bool gpuRouteAvailable,
            VideoInputGpuInputLocation inputLocation = VideoInputGpuInputLocation.CpuPayload)
        {
            ArgumentNullException.ThrowIfNull(plan);
            var decodedGpuInput = inputLocation == VideoInputGpuInputLocation.GpuDecodedTexture;
            var gpuReason = "";
            D3D11SourceRgbReconstructionOptions decodedOptions = default;
            var supported = inputLocation switch
            {
                VideoInputGpuInputLocation.GpuDecodedTexture =>
                    D3D11SourceRgbReconstructionOptions.TryCreateDecodedGpuInput(
                        plan, out decodedOptions, out gpuReason),
                VideoInputGpuInputLocation.CpuPayload => D3D11SourceRgbVideoInputRoute.SupportsCpuInput(plan),
                _ => false,
            };
            var staticVerdict = supported
                ? VideoInputCapabilityVerdict.Yes
                : VideoInputCapabilityVerdict.No(
                    decodedGpuInput && gpuReason == "gpu-decoded-input-unsupported"
                        ? VideoInputCapabilityFailure.UnsupportedGpuInputLocation
                        : ClassifyGpuPlan(plan));
            var runtimeVerdict = !supported
                ? staticVerdict
                : VideoInputCapabilityVerdict.No(gpuRouteAvailable
                    ? VideoInputCapabilityFailure.RuntimeProofRequired
                    : VideoInputCapabilityFailure.RuntimeDeviceUnavailable);
            return new(VideoInputCapabilityVerdict.Yes, staticVerdict, runtimeVerdict,
                VideoInputCapabilityVerdict.Yes, plan, inputLocation, decodedGpuInput && supported ? decodedOptions : null);
        }

        private static VideoInputCapabilityFailure ClassifyGpuPlan(SourceRgbReconstructionPlan plan) =>
            SourceRgbReconstructionPlanner.GetStorageDetails(plan.Source.Storage) is null
                ? VideoInputCapabilityFailure.UnsupportedStorage
            : plan.SourceColor.Range != DecodedColorRange.Limited
                ? VideoInputCapabilityFailure.UnsupportedRange
            : plan.SourceColor.Transfer is not (DecodedColorTransfer.Bt709 or DecodedColorTransfer.Smpte170M or DecodedColorTransfer.Srgb)
                ? VideoInputCapabilityFailure.UnsupportedTransfer
            : VideoInputCapabilityFailure.UnsupportedCanonicalPlan;

        private static VideoInputCapabilityFailure MapFailure(
            CanonicalPlanFailure failure,
            DecodedStorageDescriptor storage,
            ResolvedSourceColor color) => failure switch
            {
                CanonicalPlanFailure.UnsupportedStorage => VideoInputCapabilityFailure.UnsupportedStorage,
                CanonicalPlanFailure.UnsupportedBitDepth => VideoInputCapabilityFailure.UnsupportedBitDepth,
                CanonicalPlanFailure.UnsupportedChromaLocation => VideoInputCapabilityFailure.UnsupportedChromaLocation,
                CanonicalPlanFailure.InvalidDimensions => VideoInputCapabilityFailure.InvalidDimensions,
                CanonicalPlanFailure.UnsupportedAlpha => VideoInputCapabilityFailure.UnsupportedAlpha,
                CanonicalPlanFailure.UnsupportedColorMetadata when color.Range is not
                    (DecodedColorRange.Limited or DecodedColorRange.Full) => VideoInputCapabilityFailure.UnsupportedRange,
                CanonicalPlanFailure.UnsupportedColorMetadata when color.Transfer is not
                    (DecodedColorTransfer.Bt709 or DecodedColorTransfer.Pq or DecodedColorTransfer.Hlg
                        or DecodedColorTransfer.Smpte170M or DecodedColorTransfer.Srgb)
                    => VideoInputCapabilityFailure.UnsupportedTransfer,
                CanonicalPlanFailure.UnsupportedColorMetadata when
                    storage.Storage is DecodedPixelStorage.Bgra or DecodedPixelStorage.Rgba
                    && color.Range != DecodedColorRange.Full => VideoInputCapabilityFailure.UnsupportedRange,
                CanonicalPlanFailure.UnsupportedColorMetadata when
                    storage.Storage == DecodedPixelStorage.Yuv420P12Le
                    && color.Range != DecodedColorRange.Limited => VideoInputCapabilityFailure.UnsupportedRange,
                CanonicalPlanFailure.UnsupportedColorMetadata => VideoInputCapabilityFailure.UnsupportedColor,
                _ => VideoInputCapabilityFailure.UnsupportedCanonicalPlan,
            };
    }
}

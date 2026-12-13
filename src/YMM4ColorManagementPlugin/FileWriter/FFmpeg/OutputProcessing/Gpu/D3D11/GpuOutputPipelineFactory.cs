using YMM4ColorManagementPlugin.Rendering.DirectX;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Completion;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11
{
    /// <summary>変更不可の出力計画を受理した後、ジョブが使う D3D11 出力パイプラインを構築します。</summary>
    internal static class GpuOutputPipelineFactory
    {
        internal static bool IsEligible(ResolvedEncodingPlan plan, WriterColorTransformPlan transform) =>
            GpuOutputSupportDecision.Evaluate(ResolvedOutputImagePlan.Resolve(plan, transform)).IsSupported;

        internal static bool IsSdrEligible(ResolvedEncodingPlan plan, WriterColorTransformPlan transform) =>
            GpuOutputSupportDecision.Evaluate(ResolvedOutputImagePlan.Resolve(plan, transform)) is { IsSupported: true, Profile: GpuOutputProfile.Sdr };

        internal static bool IsPqEligible(ResolvedEncodingPlan plan, WriterColorTransformPlan transform) =>
            GpuOutputSupportDecision.Evaluate(ResolvedOutputImagePlan.Resolve(plan, transform)) is { IsSupported: true, Profile: GpuOutputProfile.Pq };

        internal static bool IsHlgEligible(ResolvedEncodingPlan plan, WriterColorTransformPlan transform) =>
            GpuOutputSupportDecision.Evaluate(ResolvedOutputImagePlan.Resolve(plan, transform)) is { IsSupported: true, Profile: GpuOutputProfile.Hlg };

        internal static GpuOutputProcessor Create(ID3D11Device device, ResolvedOutputImagePlan plan, GpuOutputSupportDecision support,
            Func<ID3D11Device, int, int, IColorTextureTransform> colorFactory, WriterMemoryServices memoryServices,
            GpuCompletionQueue completions, int readbackDepth)
        {
            ArgumentNullException.ThrowIfNull(device);
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(support);
            var expected = GpuOutputSupportDecision.Evaluate(plan);
            if (support != expected)
            {
                throw new InvalidOperationException("GPU output support decision does not match the resolved output plan.");
            }

            if (!support.IsSupported)
            {
                throw new NotSupportedException("The GPU output pipeline supports resolved RGB/YUV output with encoded RGB resize.");
            }

            return new GpuOutputProcessor(device, plan, support, colorFactory, memoryServices, completions, readbackDepth);
        }

        internal static bool IsCapabilityRejection(Exception error) => error is GpuOutputCapabilityException;

        internal static bool IsPreSubmitCapabilityFailure(SharpGenException error)
            => error.HResult == unchecked((int)0x887A0004); // DXGI_ERROR_UNSUPPORTED
    }

    internal sealed class GpuOutputCapabilityException : NotSupportedException
    {
        internal GpuOutputCapabilityException(string reason) : base(reason) { }
        internal GpuOutputCapabilityException(string reason, Exception innerException) : base(reason, innerException) { }
    }
}

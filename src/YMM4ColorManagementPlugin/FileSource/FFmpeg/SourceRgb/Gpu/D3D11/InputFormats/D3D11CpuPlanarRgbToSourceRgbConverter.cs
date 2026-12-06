using System.IO;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats
{
    // 共通シェーダーで読み取るまで、元の GBR 面を整数形式で保持する。
    // 一時的なネイティブ資源はこの変換器で作り、処理中に必要な参照は完了を扱う既存の所有者に保持させる。
    internal static class D3D11CpuPlanarRgbToSourceRgbConverter
    {
        private const int EncodingCount = D3D11CpuPackedRgbToSourceRgbConverter.ProgramCount;
        private static readonly Lazy<byte[]>[] Shaders = Enumerable.Range(0, 6 * EncodingCount)
            .Select(index => new Lazy<byte[]>(() => Compile(8 + ((index % (3 * EncodingCount)) / EncodingCount) * 2, index % EncodingCount, index >= 3 * EncodingCount))).ToArray();
        internal static byte[] GetBytecode(SourceRgbReconstructionPlan plan, bool preparation = false, CancellationToken cancellation = default)
        {
            if (!Supports(plan))
            {
                throw new NotSupportedException("cpu-planar-rgb-gpu-plan-unsupported");
            }

            var index = ((plan.Source.BitDepth - 8) / 2) * EncodingCount + D3D11CpuPackedRgbToSourceRgbConverter.GetProgramIndex(plan)
                + (plan.SourceColor.Range == DecodedColorRange.Limited ? 3 * EncodingCount : 0);
            return CanonicalShaderBytecodePreparation.Get(Shaders, index, i => Compile(8 + ((i % (3 * EncodingCount)) / EncodingCount) * 2, i % EncodingCount, i >= 3 * EncodingCount), preparation, cancellation);
        }

        internal static bool Supports(SourceRgbReconstructionPlan plan) => (plan.Source.Storage, plan.Source.BitDepth) is
            (DecodedPixelStorage.Gbrp, 8) or (DecodedPixelStorage.Gbrp10Le, 10) or (DecodedPixelStorage.Gbrp12Le, 12)
            && D3D11CpuPackedRgbToSourceRgbConverter.SupportsColor(plan);

        private static byte[] Compile(int bitDepth, int index, bool limitedRange)
        {
            var source = SourceRgbShaderSource.PlanarRgb(bitDepth, limitedRange);
            using var blob = Compiler.Compile(source, "Ymm4EncodingMain", "VideoCpuPlanarRgb.hlsl", "cs_5_0");
            return blob.AsBytes();
        }

        internal static unsafe void ConvertAndWait(D3D11DeviceSubmissionOwner owner, DecodedFrame frame,
            SourceRgbReconstructionPlan plan, ID3D11Texture2D target, TimeSpan timeout, Action<D3D11SubmissionState> observe)
        {
            owner.VerifyAccess();
            if (!Supports(plan))
            {
                throw new NotSupportedException("cpu-planar-rgb-gpu-plan-unsupported");
            }

            if (!frame.Storage.HasSameVisibleStorageAs(plan.Source) || frame.Validate() != DecodedFrameValidationFailure.None)
            {
                throw new ArgumentException("cpu-planar-rgb-frame-invalid", nameof(frame));
            }

            var budget = owner.Capacity;
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(frame.Payload.Data, out var payload) && payload.Array is { } array)
            {
                budget?.Cpu.AdoptBytes(array, "video-cpu-input-payload");
            }

            using var memory = InputMemoryShare.Own(InputResourceMemory.Reserve(budget, frame.Payload.Planes.Sum(p => checked((long)p.RowBytes * p.Rows)), 0, "video-cpu-upload"));
            List<ID3D11DeviceChild> resources = new(6);
            List<ID3D11ShaderResourceView> views = new(3);
            try
            {
                using (var bytes = frame.Payload.Data.Pin())
                {
                    foreach (var component in new[] { DecodedPlaneComponent.Red, DecodedPlaneComponent.Green, DecodedPlaneComponent.Blue })
                    {
                        var plane = frame.Payload.GetPlane(component);
                        var format = plane.ContainerBits == 8 ? Format.R8_UInt : Format.R16_UInt;
                        var texture = owner.Device.CreateTexture2D(new Texture2DDescription(format, frame.Storage.Width, frame.Storage.Height,
                            mipLevels: 1, bindFlags: BindFlags.ShaderResource, usage: ResourceUsage.Immutable),
                            [new SubresourceData((nint)((byte*)bytes.Pointer + plane.Offset), plane.Stride)]);
                        resources.Add(texture);
                        var view = owner.Device.CreateShaderResourceView(texture);
                        resources.Add(view);
                        views.Add(view);
                    }
                }

                memory?.Commit();
                D3D11ColorEncodingDispatch.Execute(owner, frame.Storage.Width, frame.Storage.Height, target,
                    GetBytecode(plan), views.ToArray(), resources.ToArray(), timeout, observe, physicalMemory: [memory]);
            }
            finally { D3D11ColorEncodingDispatch.DisposePhysical(memory, resources.AsEnumerable().Reverse()); }
        }
    }
}

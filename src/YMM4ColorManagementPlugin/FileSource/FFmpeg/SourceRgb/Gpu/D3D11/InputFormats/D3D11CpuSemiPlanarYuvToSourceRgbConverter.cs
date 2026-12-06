// ビット深度、色差の下寄せ、レンジ、色符号化の組をシェーダーの添字にまとめ、コンパイル時に復元する。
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
    internal static class D3D11CpuSemiPlanarYuvToSourceRgbConverter
    {
        private const int EncodingCount = D3D11CpuPackedRgbToSourceRgbConverter.ProgramCount;
        private static readonly Lazy<byte[]>[] Shaders = Enumerable.Range(0, 8 * EncodingCount)
            .Select(index => new Lazy<byte[]>(() => Compile(index))).ToArray();
        internal static byte[] GetBytecode(SourceRgbReconstructionPlan plan, bool preparation = false, CancellationToken cancellation = default)
        {
            if (!Supports(plan))
            {
                throw new NotSupportedException("cpu-semiplanar-yuv-gpu-plan-unsupported");
            }

            var index = (((plan.Source.BitDepth - 8) / 2 * 2 + (plan.ChromaReconstruction.BottomSited ? 1 : 0)) * 2
                + (plan.SourceColor.Range == DecodedColorRange.Limited ? 1 : 0)) * EncodingCount + D3D11CpuPackedRgbToSourceRgbConverter.GetProgramIndex(plan);
            return CanonicalShaderBytecodePreparation.Get(Shaders, index, i => Compile(i), preparation, cancellation);
        }
        internal static bool Supports(SourceRgbReconstructionPlan plan) => (plan.Source.Storage, plan.Source.BitDepth) is
            (DecodedPixelStorage.Nv12, 8) or (DecodedPixelStorage.P010, 10)
            && plan.SourceColor.Range is DecodedColorRange.Full or DecodedColorRange.Limited
            && (plan.SourceColor.Primaries, plan.MatrixDecode.Policy) is
                (DecodedColorPrimaries.Bt709, MatrixDecodePolicy.Bt709Ncl) or (DecodedColorPrimaries.Bt2020, MatrixDecodePolicy.Bt2020Ncl)
                or (DecodedColorPrimaries.Smpte170M, MatrixDecodePolicy.Bt601) or (DecodedColorPrimaries.Bt470Bg, MatrixDecodePolicy.Bt601)
            && D3D11CpuPackedRgbToSourceRgbConverter.SupportsEncoding(plan);
        private static byte[] Compile(int index)
        {
            var encoding = index % EncodingCount;
            index /= EncodingCount;
            var limited = index % 2 == 1;
            index /= 2;
            var bottom = index % 2 == 1;
            var bits = 8 + index / 2 * 2;
            var (kr, kb) = D3D11CpuPackedRgbToSourceRgbConverter.GetLumaCoefficients(encoding);
            var source = SourceRgbShaderSource.Yuv(bits, 2, 2, bottom, limited,
                kr, kb, true);
            using var blob = Compiler.Compile(source, "Ymm4EncodingMain", "VideoCpuSemiPlanarYuv.hlsl", "cs_5_0");
            return blob.AsBytes();
        }
        internal static unsafe void ConvertAndWait(D3D11DeviceSubmissionOwner owner, DecodedFrame frame,
            SourceRgbReconstructionPlan plan, ID3D11Texture2D target, TimeSpan timeout, Action<D3D11SubmissionState> observe)
        {
            owner.VerifyAccess();
            if (!Supports(plan))
            {
                throw new NotSupportedException("cpu-semiplanar-yuv-gpu-plan-unsupported");
            }

            if (!frame.Storage.HasSameVisibleStorageAs(plan.Source) || frame.Validate() != DecodedFrameValidationFailure.None)
            {
                throw new ArgumentException("cpu-semiplanar-yuv-frame-invalid", nameof(frame));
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
                    foreach (var component in new[] { DecodedPlaneComponent.Luma, DecodedPlaneComponent.ChromaBlueRedInterleaved })
                    {
                        var plane = frame.Payload.GetPlane(component);
                        var uv = component == DecodedPlaneComponent.ChromaBlueRedInterleaved;
                        var format = plane.ContainerBits == 8 ? (uv ? Format.R8G8_UInt : Format.R8_UInt) : (uv ? Format.R16G16_UInt : Format.R16_UInt);
                        var texture = owner.Device.CreateTexture2D(new Texture2DDescription(format, plane.RowBytes / (plane.ContainerBits / 8) / (uv ? 2 : 1), plane.Rows,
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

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
    // 未変換の Y、Cb、Cr の各面は、別々のオフセットと行ピッチを持つ。
    // 生成側の GPU 処理が終わるまで、既存のコマンド発行側がネイティブ参照を保持する。
    internal static class D3D11CpuPlanarYuvToSourceRgbConverter
    {
        // ビット深度、間引き、色差位置、レンジ、色符号化の対応する組み合わせだけを用意する。
        private const int EncodingCount = D3D11CpuPackedRgbToSourceRgbConverter.ProgramCount;
        private static readonly Lazy<byte[]>[] Shaders = Enumerable.Range(0, 36 * EncodingCount)
            .Select(index => new Lazy<byte[]>(() => Compile(index))).ToArray();
        internal static byte[] GetBytecode(SourceRgbReconstructionPlan plan, bool preparation = false, CancellationToken cancellation = default)
        {
            if (!Supports(plan))
            {
                throw new NotSupportedException("cpu-planar-yuv-gpu-plan-unsupported");
            }

            var chroma = plan.ChromaReconstruction;
            var sampling = chroma.VerticalSubsampling == 2 ? 0 : chroma.HorizontalSubsampling == 2 ? 1 : 2;
            var index = ((((plan.Source.BitDepth - 8) / 2 * 3 + sampling) * 2 + (chroma.BottomSited ? 1 : 0)) * 2
                + (plan.SourceColor.Range == DecodedColorRange.Limited ? 1 : 0)) * EncodingCount + D3D11CpuPackedRgbToSourceRgbConverter.GetProgramIndex(plan);
            return CanonicalShaderBytecodePreparation.Get(Shaders, index, i => Compile(i), preparation, cancellation);
        }

        internal static bool Supports(SourceRgbReconstructionPlan plan) => (plan.Source.Storage, plan.Source.BitDepth) is
            (DecodedPixelStorage.Yuv420P, 8) or (DecodedPixelStorage.Yuv420P10Le, 10) or (DecodedPixelStorage.Yuv420P12Le, 12)
            or (DecodedPixelStorage.Yuv422P, 8) or (DecodedPixelStorage.Yuv422P10Le, 10) or (DecodedPixelStorage.Yuv422P12Le, 12)
            or (DecodedPixelStorage.Yuv444P, 8) or (DecodedPixelStorage.Yuv444P10Le, 10) or (DecodedPixelStorage.Yuv444P12Le, 12)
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
            index /= 2;
            var sampling = index % 3;
            var bits = 8 + (index / 3) * 2;
            // 4:2:2 と 4:4:4 では下寄せを使わないため、有効な計画ではこのフラグが選ばれない。
            var (kr, kb) = D3D11CpuPackedRgbToSourceRgbConverter.GetLumaCoefficients(encoding);
            var source = SourceRgbShaderSource.Yuv(bits,
                sampling == 2 ? 1 : 2, sampling == 0 ? 2 : 1, bottom && sampling == 0, limited,
                kr, kb);
            using var blob = Compiler.Compile(source, "Ymm4EncodingMain", "VideoCpuPlanarYuv.hlsl", "cs_5_0");
            return blob.AsBytes();
        }

        internal static unsafe void ConvertAndWait(D3D11DeviceSubmissionOwner owner, DecodedFrame frame,
            SourceRgbReconstructionPlan plan, ID3D11Texture2D target, TimeSpan timeout, Action<D3D11SubmissionState> observe)
        {
            owner.VerifyAccess();
            if (!Supports(plan))
            {
                throw new NotSupportedException("cpu-planar-yuv-gpu-plan-unsupported");
            }

            if (!frame.Storage.HasSameVisibleStorageAs(plan.Source) || frame.Validate() != DecodedFrameValidationFailure.None)
            {
                throw new ArgumentException("cpu-planar-yuv-frame-invalid", nameof(frame));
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
                    foreach (var component in new[] { DecodedPlaneComponent.Luma, DecodedPlaneComponent.ChromaBlueDifference, DecodedPlaneComponent.ChromaRedDifference })
                    {
                        var plane = frame.Payload.GetPlane(component);
                        var format = plane.ContainerBits == 8 ? Format.R8_UInt : Format.R16_UInt;
                        var texture = owner.Device.CreateTexture2D(new Texture2DDescription(format, plane.RowBytes / (plane.ContainerBits / 8), plane.Rows,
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

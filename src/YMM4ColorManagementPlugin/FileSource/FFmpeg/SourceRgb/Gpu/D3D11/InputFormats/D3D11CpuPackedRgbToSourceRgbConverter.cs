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
    // 不透明なパック済みバイトを元の配置でアップロードする。公開先は呼び出し側が所有する。
    // GPU が完了するまで、既存の発行側がネイティブ入力をすべて保持する。
    internal static class D3D11CpuPackedRgbToSourceRgbConverter
    {
        internal const int ProgramCount = 8;
        // パラメーター、色定義、出力単位が固定されたシェーダーを使う。
        private static readonly string[] ProgramIds = ["bt709-d65-gamma-2.4","bt2020-d65-gamma-2.4",
            "bt709-d65-pq","bt2020-d65-pq","bt709-d65-hlg","bt2020-d65-hlg",
            "smpte170m-d65-gamma-2.4","bt470bg-d65-gamma-2.4"];
        private static readonly Lazy<byte[]>[] Shaders = Enumerable.Range(0, 2 * ProgramCount)
            .Select(index => new Lazy<byte[]>(() => Compile(index % ProgramCount, index >= ProgramCount))).ToArray();
        internal static byte[] GetBytecode(SourceRgbReconstructionPlan plan, bool preparation = false, CancellationToken cancellation = default)
        {
            if (!Supports(plan))
            {
                throw new NotSupportedException("cpu-packed-rgb-gpu-plan-unsupported");
            }

            var index = GetProgramIndex(plan) + (plan.SourceColor.Range == DecodedColorRange.Limited ? ProgramCount : 0);
            return CanonicalShaderBytecodePreparation.Get(Shaders, index, i => Compile(i % ProgramCount, i >= ProgramCount), preparation, cancellation);
        }

        internal static bool Supports(SourceRgbReconstructionPlan plan) =>
            plan.Source.Storage is DecodedPixelStorage.Bgra or DecodedPixelStorage.Rgba
            && plan.Source.BitDepth == 8 && SupportsColor(plan);

        internal static bool SupportsColor(SourceRgbReconstructionPlan plan) => plan.SourceColor.Range is DecodedColorRange.Full or DecodedColorRange.Limited
            && plan.MatrixDecode.Policy == MatrixDecodePolicy.IdentityRgb
            && SupportsEncoding(plan);

        internal static bool SupportsEncoding(SourceRgbReconstructionPlan plan) =>
            (plan.SourceColor.Primaries, plan.SourceColor.Transfer) is
                (DecodedColorPrimaries.Bt709 or DecodedColorPrimaries.Bt2020,
                    DecodedColorTransfer.Bt709 or DecodedColorTransfer.Smpte170M or DecodedColorTransfer.Pq or DecodedColorTransfer.Hlg)
                or (DecodedColorPrimaries.Bt709, DecodedColorTransfer.Srgb)
                or (DecodedColorPrimaries.Smpte170M or DecodedColorPrimaries.Bt470Bg, DecodedColorTransfer.Smpte170M);

        private static byte[] Compile(int index, bool limitedRange)
        {
            using var blob = Compiler.Compile(SourceRgbShaderSource.Packed(limitedRange),
                "Ymm4EncodingMain", "VideoCpuPackedRgb.hlsl", "cs_5_0");
            return blob.AsBytes();
        }

        internal static (double Kr, double Kb) GetLumaCoefficients(int index) => index switch
        {
            6 or 7 => (.299, .114),
            _ => index % 2 == 0 ? (.2126, .0722) : (.2627, .0593),
        };

        internal static int GetProgramIndex(SourceRgbReconstructionPlan plan) => plan.SourceColor.Primaries switch
        {
            DecodedColorPrimaries.Smpte170M => 6,
            DecodedColorPrimaries.Bt470Bg => 7,
            _ => (plan.SourceColor.Transfer switch
            {
                DecodedColorTransfer.Bt709 or DecodedColorTransfer.Smpte170M or DecodedColorTransfer.Srgb => 0,
                DecodedColorTransfer.Pq => 2,
                DecodedColorTransfer.Hlg => 4,
                _ => throw new NotSupportedException("raw-rgb-gpu-transfer-unsupported"),
            }) + (plan.SourceColor.Primaries == DecodedColorPrimaries.Bt709 ? 0 : 1),
        };

        internal static unsafe void ConvertAndWait(D3D11DeviceSubmissionOwner owner, DecodedFrame frame,
            SourceRgbReconstructionPlan plan, ID3D11Texture2D target, TimeSpan timeout, Action<D3D11SubmissionState> observe)
        {
            owner.VerifyAccess();
            if (!Supports(plan))
            {
                throw new NotSupportedException("cpu-packed-rgb-gpu-plan-unsupported");
            }

            if (!frame.Storage.HasSameVisibleStorageAs(plan.Source) || frame.Validate() != DecodedFrameValidationFailure.None)
            {
                throw new ArgumentException("cpu-packed-rgb-frame-invalid", nameof(frame));
            }

            var width = frame.Storage.Width;
            var height = frame.Storage.Height;
            var device = owner.Device;
            var plane = frame.Payload.GetPlane(DecodedPlaneComponent.PackedColor);
            var format = frame.Storage.Storage == DecodedPixelStorage.Bgra ? Format.B8G8R8A8_UNorm : Format.R8G8B8A8_UNorm;
            var budget = owner.Capacity;
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(frame.Payload.Data, out var payload) && payload.Array is { } array)
            {
                budget?.Cpu.AdoptBytes(array, "video-cpu-input-payload");
            }

            using var memory = InputMemoryShare.Own(InputResourceMemory.Reserve(budget, frame.Payload.Planes.Sum(p => checked((long)p.RowBytes * p.Rows)), 0, "video-cpu-upload"));
            ID3D11Texture2D? input = null;
            ID3D11ShaderResourceView? source = null;
            try
            {
                using (var bytes = frame.Payload.Data.Pin())
                {
                    input = device.CreateTexture2D(new Texture2DDescription(format, width, height, mipLevels: 1, bindFlags: BindFlags.ShaderResource, usage: ResourceUsage.Immutable),
                        [new SubresourceData((nint)((byte*)bytes.Pointer + plane.Offset), plane.Stride)]);
                }

                memory?.Commit();
                source = device.CreateShaderResourceView(input);
                D3D11ColorEncodingDispatch.Execute(owner, width, height, target, GetBytecode(plan),
                    [source], [input, source], timeout, observe, physicalMemory: [memory]);
            }
            finally { D3D11ColorEncodingDispatch.DisposePhysical(memory, [source, input]); }
        }
    }
}

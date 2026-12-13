// SourceRgbReconstructionPlanner の計画を、5 入口で共用する定数バッファーに写す。
using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11
{
    // ShaderConstants.hlsli の b0 と同じ順序で、末尾のパディングを含む 16 バイトのレジスター 5 個に格納する。
    [StructLayout(LayoutKind.Explicit, Size = ByteSize)]
    internal readonly record struct D3D11SourceRgbReconstructionOptions(
        [field: FieldOffset(0)] float LumaCodeOffset,
        [field: FieldOffset(4)] float LumaCodeRange,
        [field: FieldOffset(8)] float ChromaCodeOffset,
        [field: FieldOffset(12)] float ChromaCodeRange,
        [field: FieldOffset(16)] float Kr,
        [field: FieldOffset(20)] float Kb,
        [field: FieldOffset(24)] float Kg,
        [field: FieldOffset(28)] uint ValidatePixels,
        [field: FieldOffset(32)] uint OutputWidth,
        [field: FieldOffset(36)] uint OutputHeight,
        [field: FieldOffset(40)] float SampleCodeScale,
        [field: FieldOffset(44)] uint SampleRightShift,
        [field: FieldOffset(48)] uint HorizontalSubsampling,
        [field: FieldOffset(52)] uint VerticalSubsampling,
        [field: FieldOffset(56)] uint BottomSited,
        [field: FieldOffset(60)] uint PackingKind,
        [field: FieldOffset(64)] float AlphaCodeMaximum)
    {
        internal const int ByteSize = 80;

        internal static D3D11SourceRgbReconstructionOptions Create(SourceRgbReconstructionPlan plan)
        {
            // プランナーがビット深度、正のレンジ幅、YUV の行列と色差間隔を確定している。
            // RGB の入口では行列を使わないため、IdentityRgb の係数は 0 のまま渡す。
            var range = plan.RangeExpansion;
            var matrix = plan.MatrixDecode;
            var chroma = plan.ChromaReconstruction;
            var construction = plan.IntegerConstruction;
            var codeScale = (1 << construction.ContainerBits) - 1;

            return new(
                (float)range.LumaCodeOffset, (float)range.LumaCodeRange,
                (float)range.ChromaCodeOffset, (float)range.ChromaCodeRange,
                (float)matrix.Kr, (float)matrix.Kb, (float)matrix.Kg, 0,
                checked((uint)plan.Source.Width), checked((uint)plan.Source.Height), codeScale, construction.RightShift,
                checked((uint)chroma.HorizontalSubsampling), checked((uint)chroma.VerticalSubsampling),
                chroma.BottomSited ? 1u : 0u, (uint)construction.Packing, construction.AlphaCodeMaximum);
        }

        internal D3D11SourceRgbReconstructionOptions WithPixelValidation(bool enabled) =>
            this with { ValidatePixels = enabled ? 1u : 0u };

        internal static bool TryCreateDecodedGpuInput(SourceRgbReconstructionPlan plan,
            out D3D11SourceRgbReconstructionOptions options, out string reason)
        {
            ArgumentNullException.ThrowIfNull(plan);
            var prefix = plan.Source.Storage switch
            {
                DecodedPixelStorage.Nv12 => "gpu-h1-nv12",
                DecodedPixelStorage.Bgra => "gpu-bgra",
                DecodedPixelStorage.Rgba => "gpu-rgba",
                DecodedPixelStorage.X2Bgr10Le => "gpu-x2bgr10",
                DecodedPixelStorage.P010 => "gpu-p010",
                DecodedPixelStorage.P012 => "gpu-p012",
                DecodedPixelStorage.Yuy2 => "gpu-yuy2",
                DecodedPixelStorage.Y210 => "gpu-y210",
                DecodedPixelStorage.Y212 => "gpu-y212",
                DecodedPixelStorage.Ayuv => "gpu-ayuv",
                DecodedPixelStorage.Y410 => "gpu-y410",
                DecodedPixelStorage.Y412 => "gpu-y412",
                _ => null,
            };
            if (prefix is null)
            {
                options = default;
                reason = "gpu-decoded-input-unsupported";
                return false;
            }

            options = Create(plan);
            reason = $"{prefix}-plan-supported";
            return true;
        }
    }
}

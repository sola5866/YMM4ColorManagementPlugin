// 共通の色変換計画からD3D11シェーダーの設定を組み立てる。
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11
{
    internal readonly record struct D3D11SourceRgbReconstructionOptions(
        float LumaCodeOffset,
        float LumaCodeRange,
        float ChromaCodeOffset,
        float ChromaCodeRange,
        float Kr,
        float Kb,
        float Kg,
        float SampleCodeScale,
        float SampleCodeDivisor,
        int HorizontalSubsampling,
        int VerticalSubsampling,
        bool BottomSited)
    {
        // 復号済み GPU サーフェスと CPU からアップロードする面は入力経路が異なる。
        // 対応する格納形式の振り分けを各変換器の近くに置く。
        internal static bool TryCreateDecodedGpuInput(
            SourceRgbReconstructionPlan plan,
            out D3D11SourceRgbReconstructionOptions options,
            out string reason)
        {
            ArgumentNullException.ThrowIfNull(plan);
            return plan.Source.Storage switch
            {
                DecodedPixelStorage.Bgra => TryCreateForStorage(plan, DecodedPixelStorage.Bgra, 8,
                    StorageInterpretationPolicy.PackedBgraUnsigned8,
                    "gpu-bgra", out options, out reason),
                DecodedPixelStorage.Rgba => TryCreateForStorage(plan, DecodedPixelStorage.Rgba, 8,
                    StorageInterpretationPolicy.PackedRgbaUnsigned8,
                    "gpu-rgba", out options, out reason),
                DecodedPixelStorage.X2Bgr10Le => TryCreateForStorage(plan, DecodedPixelStorage.X2Bgr10Le, 10,
                    StorageInterpretationPolicy.PackedX2BgrUnsigned10In32Le,
                    "gpu-x2bgr10", out options, out reason),
                DecodedPixelStorage.Nv12 => TryCreateNv12(plan, out options, out reason),
                DecodedPixelStorage.P010 => TryCreateP010(plan, out options, out reason),
                DecodedPixelStorage.P012 => TryCreateForStorage(plan, DecodedPixelStorage.P012, 12,
                    StorageInterpretationPolicy.SemiPlanarYuv420Unsigned12In16LeMsbUv,
                    "gpu-p012", out options, out reason),
                DecodedPixelStorage.Yuy2 => TryCreateForStorage(plan, DecodedPixelStorage.Yuy2, 8,
                    StorageInterpretationPolicy.PackedYuv422Unsigned8Yuyv,
                    "gpu-yuy2", out options, out reason),
                DecodedPixelStorage.Y210 => TryCreateForStorage(plan, DecodedPixelStorage.Y210, 10,
                    StorageInterpretationPolicy.PackedYuv422Unsigned10In16LeMsbYuyv,
                    "gpu-y210", out options, out reason),
                DecodedPixelStorage.Y212 => TryCreateForStorage(plan, DecodedPixelStorage.Y212, 12,
                    StorageInterpretationPolicy.PackedYuv422Unsigned12In16LeMsbYuyv,
                    "gpu-y212", out options, out reason),
                DecodedPixelStorage.Ayuv => TryCreateForStorage(plan, DecodedPixelStorage.Ayuv, 8,
                    StorageInterpretationPolicy.PackedYuv444Unsigned8Vuyx,
                    "gpu-ayuv", out options, out reason),
                DecodedPixelStorage.Y410 => TryCreateForStorage(plan, DecodedPixelStorage.Y410, 10,
                    StorageInterpretationPolicy.PackedYuv444Unsigned10In32Le,
                    "gpu-y410", out options, out reason),
                DecodedPixelStorage.Y412 => TryCreateForStorage(plan, DecodedPixelStorage.Y412, 12,
                    StorageInterpretationPolicy.PackedYuv444Unsigned12In16LeMsb,
                    "gpu-y412", out options, out reason),
                _ => Unsupported("gpu-decoded-input-unsupported", out options, out reason),
            };
        }

        internal static bool TryCreateNv12(
            SourceRgbReconstructionPlan plan,
            out D3D11SourceRgbReconstructionOptions options,
            out string reason)
            => TryCreateForStorage(plan,
                DecodedPixelStorage.Nv12,
                8,
                StorageInterpretationPolicy.SemiPlanarYuv420Unsigned8Uv,
                "gpu-h1-nv12", out options, out reason);

        internal static bool TryCreateP010(
            SourceRgbReconstructionPlan plan,
            out D3D11SourceRgbReconstructionOptions options,
            out string reason)
            => TryCreateForStorage(plan,
                DecodedPixelStorage.P010,
                10,
                StorageInterpretationPolicy.SemiPlanarYuv420Unsigned10In16LeMsbUv,
                "gpu-p010", out options, out reason);

        private static bool TryCreateForStorage(
            SourceRgbReconstructionPlan plan,
            DecodedPixelStorage storage,
            int bitDepth,
            StorageInterpretationPolicy interpretation,
            string reasonPrefix,
            out D3D11SourceRgbReconstructionOptions options,
            out string reason)
        {
            ArgumentNullException.ThrowIfNull(plan);
            if ((plan.Source.Storage, plan.Source.BitDepth, plan.StorageInterpretation) !=
                (storage, bitDepth, interpretation))
            {
                return Unsupported($"{reasonPrefix}-storage-unsupported", out options, out reason);
            }
            var packed = storage is DecodedPixelStorage.Bgra or DecodedPixelStorage.Rgba
                or DecodedPixelStorage.X2Bgr10Le;
            var subsampling = DecodedStorageIdentity.GetChromaSubsampling(storage);
            var validMatrix = packed
                ? plan.MatrixDecode.Policy == MatrixDecodePolicy.IdentityRgb
                    && plan.ChromaReconstruction is
                    {
                        Policy: ChromaReconstructionPolicy.None,
                        HorizontalSubsampling: 1, VerticalSubsampling: 1
                    }
                : plan.MatrixDecode.Policy == (plan.SourceColor.Primaries switch
                {
                    DecodedColorPrimaries.Bt709 => MatrixDecodePolicy.Bt709Ncl,
                    DecodedColorPrimaries.Bt2020 => MatrixDecodePolicy.Bt2020Ncl,
                    _ => MatrixDecodePolicy.Bt601,
                })
                    && plan.ChromaReconstruction is
                    { HorizontalSubsampling: > 0, VerticalSubsampling: > 0 }
                    && (plan.ChromaReconstruction.HorizontalSubsampling,
                        plan.ChromaReconstruction.VerticalSubsampling) == (subsampling ?? (2, 2))
                    && plan.ChromaReconstruction.Policy == (subsampling switch
                    {
                        (2, 1) => ChromaReconstructionPolicy.Nearest422Sample,
                        (1, 1) => ChromaReconstructionPolicy.Nearest444Sample,
                        _ => ChromaReconstructionPolicy.Nearest420Sample,
                    });
            if (!validMatrix || plan.SourceColor.Range is not (DecodedColorRange.Limited or DecodedColorRange.Full))
            {
                return Unsupported($"{reasonPrefix}-plan-unsupported", out options, out reason);
            }

            var range = plan.RangeExpansion;
            var matrix = plan.MatrixDecode;
            var candidate = new D3D11SourceRgbReconstructionOptions(
                (float)range.LumaCodeOffset,
                (float)range.LumaCodeRange,
                (float)range.ChromaCodeOffset,
                (float)range.ChromaCodeRange,
                packed ? plan.SourceColor.Primaries switch
                {
                    DecodedColorPrimaries.Bt709 => 0.2126f,
                    DecodedColorPrimaries.Bt2020 => 0.2627f,
                    _ => 0.299f,
                }
                    : (float)matrix.Kr,
                packed ? plan.SourceColor.Primaries switch
                {
                    DecodedColorPrimaries.Bt709 => 0.0722f,
                    DecodedColorPrimaries.Bt2020 => 0.0593f,
                    _ => 0.114f,
                }
                    : (float)matrix.Kb,
                packed ? plan.SourceColor.Primaries switch
                {
                    DecodedColorPrimaries.Bt709 => 0.7152f,
                    DecodedColorPrimaries.Bt2020 => 0.6780f,
                    _ => 0.587f,
                }
                    : (float)matrix.Kg,
                bitDepth == 8 ? 255f : storage is DecodedPixelStorage.Y410
                    or DecodedPixelStorage.X2Bgr10Le ? 1023f : 65535f,
                storage is DecodedPixelStorage.P010 or DecodedPixelStorage.Y210 ? 64f
                    : storage is DecodedPixelStorage.P012 or DecodedPixelStorage.Y212 or DecodedPixelStorage.Y412 ? 16f : 1f,
                plan.ChromaReconstruction.HorizontalSubsampling,
                plan.ChromaReconstruction.VerticalSubsampling,
                plan.ChromaReconstruction.BottomSited);
            if (!candidate.IsValid())
            {
                return Unsupported($"{reasonPrefix}-constants-invalid", out options, out reason);
            }

            options = candidate;
            reason = $"{reasonPrefix}-plan-supported";
            return true;
        }

        private bool IsValid() =>
            float.IsFinite(LumaCodeOffset)
            && float.IsFinite(LumaCodeRange) && LumaCodeRange > 0
            && float.IsFinite(ChromaCodeOffset)
            && float.IsFinite(ChromaCodeRange) && ChromaCodeRange > 0
            && float.IsFinite(Kr) && Kr > 0
            && float.IsFinite(Kb) && Kb > 0
            && float.IsFinite(Kg) && Kg > 0
            && SampleCodeScale is 255f or 1023f or 65535f
            && SampleCodeDivisor is 1f or 16f or 64f
            && HorizontalSubsampling is 1 or 2
            && VerticalSubsampling is 1 or 2;

        private static bool Unsupported(
            string value,
            out D3D11SourceRgbReconstructionOptions options,
            out string reason)
        {
            options = default;
            reason = value;
            return false;
        }
    }
}

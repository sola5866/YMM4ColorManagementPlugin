// 復号した符号値から素材RGBを再構成する条件を決める。
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning
{
    internal enum CanonicalPlanFailure
    {
        None = 0,
        UnsupportedStorage,
        UnsupportedBitDepth,
        UnsupportedChromaLocation,
        InvalidDimensions,
        UnsupportedColorMetadata,
        UnsupportedAlpha,
    }

    internal enum StorageInterpretationPolicy
    {
        PlanarYuv420Unsigned8 = 1,
        PlanarYuv420Unsigned10In16Le = 2,
        SemiPlanarYuv420Unsigned8Uv = 3,
        SemiPlanarYuv420Unsigned10In16LeMsbUv = 4,
        PlanarYuv420Unsigned12In16Le = 5,
        PackedBgraUnsigned8 = 6,
        PackedRgbaUnsigned8 = 7,
        PlanarYuv422Unsigned8 = 8,
        PlanarYuv422Unsigned10In16Le = 9,
        PlanarYuv422Unsigned12In16Le = 10,
        PlanarYuv444Unsigned8 = 11,
        PlanarYuv444Unsigned10In16Le = 12,
        PlanarYuv444Unsigned12In16Le = 13,
        SemiPlanarYuv420Unsigned12In16LeMsbUv = 14,
        PackedYuv422Unsigned8Yuyv = 15,
        PackedYuv422Unsigned10In16LeMsbYuyv = 16,
        PackedYuv422Unsigned12In16LeMsbYuyv = 17,
        PackedYuv444Unsigned8Vuyx = 18,
        PackedYuv444Unsigned10In32Le = 19,
        PackedYuv444Unsigned12In16LeMsb = 20,
        PlanarGbrUnsigned8 = 21,
        PlanarGbrUnsigned10In16Le = 22,
        PlanarGbrUnsigned12In16Le = 23,
        PackedX2BgrUnsigned10In32Le = 24,
        SemiPlanarYuv422Unsigned8Uv = 25,
        SemiPlanarYuv422Unsigned10In16LeMsbUv = 26,
        PlanarYuva444Unsigned10In16Le = 27,
        PlanarYuva444Unsigned12In16Le = 28,
    }

    internal enum ChromaReconstructionPolicy
    {
        Nearest420Sample = 1,
        None = 2,
        Nearest422Sample = 3,
        Nearest444Sample = 4,
    }

    internal enum MatrixDecodePolicy
    {
        Bt709Ncl = 1,
        Bt2020Ncl = 2,
        IdentityRgb = 3,
        Bt601 = 4,
    }

    internal sealed record RangeExpansionPlan(
        double LumaCodeOffset,
        double LumaCodeRange,
        double ChromaCodeOffset,
        double ChromaCodeRange);

    internal sealed record ChromaReconstructionPlan(
        ChromaReconstructionPolicy Policy,
        int HorizontalSubsampling,
        int VerticalSubsampling,
        bool BottomSited = false);

    internal sealed record MatrixDecodePlan(
        MatrixDecodePolicy Policy,
        double Kr,
        double Kb,
        double Kg);

    internal sealed class SourceRgbReconstructionPlan
    {
        internal SourceRgbReconstructionPlan(
            DecodedStorageDescriptor source,
            ResolvedSourceColor sourceColor,
            StorageInterpretationPolicy storageInterpretation,
            RangeExpansionPlan rangeExpansion,
            ChromaReconstructionPlan chromaReconstruction,
            MatrixDecodePlan matrixDecode,
            IntegerSourceRgbConstruction integerConstruction)
        {
            Source = source;
            SourceColor = sourceColor;
            StorageInterpretation = storageInterpretation;
            RangeExpansion = rangeExpansion;
            ChromaReconstruction = chromaReconstruction;
            MatrixDecode = matrixDecode;
            IntegerConstruction = integerConstruction;
        }

        internal DecodedStorageDescriptor Source
        {
            get;
        }
        internal ResolvedSourceColor SourceColor
        {
            get;
        }
        internal StorageInterpretationPolicy StorageInterpretation
        {
            get;
        }
        internal RangeExpansionPlan RangeExpansion
        {
            get;
        }
        internal ChromaReconstructionPlan ChromaReconstruction
        {
            get;
        }
        internal MatrixDecodePlan MatrixDecode
        {
            get;
        }
        internal IntegerSourceRgbConstruction IntegerConstruction { get; }
    }

    internal static class SourceRgbReconstructionPlanner
    {
        internal static bool TryCreate(
            DecodedStorageDescriptor source,
            ResolvedSourceColor sourceColor,
            out SourceRgbReconstructionPlan? plan,
            out CanonicalPlanFailure failure)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(sourceColor);
            failure = ValidateStorage(source);
            if (failure == CanonicalPlanFailure.None)
            {
                failure = ValidateColor(sourceColor);
            }

            if (failure == CanonicalPlanFailure.None)
            {
                failure = ValidateCombination(source, sourceColor);
            }

            if (failure != CanonicalPlanFailure.None)
            {
                plan = null;
                return false;
            }

            var range = CreateRangePlan(source.BitDepth, sourceColor.Range);
            var chroma = CreateChromaPlan(source);
            var matrix = CreateMatrixPlan(sourceColor.Matrix);
            var construction = IntegerSourceRgbConstruction.Create(source, chroma, range, matrix);
            plan = new SourceRgbReconstructionPlan(
                source,
                sourceColor,
                GetStorageDetails(source.Storage)!.Value.Interpretation,
                range,
                chroma,
                matrix,
                construction);
            return true;
        }

        internal static CanonicalPlanFailure ValidateStorage(DecodedStorageDescriptor source)
        {
            var details = GetStorageDetails(source.Storage);
            if (details is null)
            {
                return CanonicalPlanFailure.UnsupportedStorage;
            }

            if (source.BitDepth != details.Value.BitDepth)
            {
                return CanonicalPlanFailure.UnsupportedBitDepth;
            }

            var rgbStorage = DecodedStorageIdentity.GetColorFamily(source.Storage) == DecodedColorFamily.Rgb;
            var subsampling = DecodedStorageIdentity.GetChromaSubsampling(source.Storage);
            var knownLocation = source.ChromaLocation is ChromaLocation.Center or ChromaLocation.Left
                or ChromaLocation.TopLeft or ChromaLocation.Top
                or ChromaLocation.BottomLeft or ChromaLocation.Bottom;
            var validLocation = rgbStorage ? source.ChromaLocation == ChromaLocation.Unknown
                : subsampling == (1, 1)
                    ? knownLocation || source.ChromaLocation == ChromaLocation.Unknown
                    : knownLocation;
            if (!validLocation || (source.IsInterlaced && subsampling is (2, 2) or (2, 1)))
            {
                return CanonicalPlanFailure.UnsupportedChromaLocation;
            }

            // 独立した面の色差は端を切り上げる。D3D11VA の連続平面の偶数制約はコピー面側で照合する。
            if (source.Width <= 0 || source.Height <= 0
                || (source.Storage is DecodedPixelStorage.Yuy2 or DecodedPixelStorage.Y210
                        or DecodedPixelStorage.Y212 && (source.Width & 1) != 0))
            {
                return CanonicalPlanFailure.InvalidDimensions;
            }

            return CanonicalPlanFailure.None;
        }

        internal static (int BitDepth, StorageInterpretationPolicy Interpretation)? GetStorageDetails(
            DecodedPixelStorage storage)
        {
            var interpretation = storage switch
            {
                DecodedPixelStorage.Yuv420P => StorageInterpretationPolicy.PlanarYuv420Unsigned8,
                DecodedPixelStorage.Yuv420P10Le => StorageInterpretationPolicy.PlanarYuv420Unsigned10In16Le,
                DecodedPixelStorage.Yuv420P12Le => StorageInterpretationPolicy.PlanarYuv420Unsigned12In16Le,
                DecodedPixelStorage.Yuv422P => StorageInterpretationPolicy.PlanarYuv422Unsigned8,
                DecodedPixelStorage.Yuv422P10Le => StorageInterpretationPolicy.PlanarYuv422Unsigned10In16Le,
                DecodedPixelStorage.Yuv422P12Le => StorageInterpretationPolicy.PlanarYuv422Unsigned12In16Le,
                DecodedPixelStorage.Yuv444P => StorageInterpretationPolicy.PlanarYuv444Unsigned8,
                DecodedPixelStorage.Yuv444P10Le => StorageInterpretationPolicy.PlanarYuv444Unsigned10In16Le,
                DecodedPixelStorage.Yuv444P12Le => StorageInterpretationPolicy.PlanarYuv444Unsigned12In16Le,
                DecodedPixelStorage.Yuva444P10Le => StorageInterpretationPolicy.PlanarYuva444Unsigned10In16Le,
                DecodedPixelStorage.Yuva444P12Le => StorageInterpretationPolicy.PlanarYuva444Unsigned12In16Le,
                DecodedPixelStorage.Nv12 => StorageInterpretationPolicy.SemiPlanarYuv420Unsigned8Uv,
                DecodedPixelStorage.P010 => StorageInterpretationPolicy.SemiPlanarYuv420Unsigned10In16LeMsbUv,
                DecodedPixelStorage.P012 => StorageInterpretationPolicy.SemiPlanarYuv420Unsigned12In16LeMsbUv,
                DecodedPixelStorage.Nv16 => StorageInterpretationPolicy.SemiPlanarYuv422Unsigned8Uv,
                DecodedPixelStorage.P210 => StorageInterpretationPolicy.SemiPlanarYuv422Unsigned10In16LeMsbUv,
                DecodedPixelStorage.Yuy2 => StorageInterpretationPolicy.PackedYuv422Unsigned8Yuyv,
                DecodedPixelStorage.Y210 => StorageInterpretationPolicy.PackedYuv422Unsigned10In16LeMsbYuyv,
                DecodedPixelStorage.Y212 => StorageInterpretationPolicy.PackedYuv422Unsigned12In16LeMsbYuyv,
                DecodedPixelStorage.Ayuv => StorageInterpretationPolicy.PackedYuv444Unsigned8Vuyx,
                DecodedPixelStorage.Y410 => StorageInterpretationPolicy.PackedYuv444Unsigned10In32Le,
                DecodedPixelStorage.Y412 => StorageInterpretationPolicy.PackedYuv444Unsigned12In16LeMsb,
                DecodedPixelStorage.Bgra => StorageInterpretationPolicy.PackedBgraUnsigned8,
                DecodedPixelStorage.Rgba => StorageInterpretationPolicy.PackedRgbaUnsigned8,
                DecodedPixelStorage.Gbrp => StorageInterpretationPolicy.PlanarGbrUnsigned8,
                DecodedPixelStorage.Gbrp10Le => StorageInterpretationPolicy.PlanarGbrUnsigned10In16Le,
                DecodedPixelStorage.Gbrp12Le => StorageInterpretationPolicy.PlanarGbrUnsigned12In16Le,
                DecodedPixelStorage.X2Bgr10Le => StorageInterpretationPolicy.PackedX2BgrUnsigned10In32Le,
                _ => (StorageInterpretationPolicy?)null,
            };
            var bitDepth = DecodedStorageIdentity.GetBitDepth(storage);
            return interpretation.HasValue && bitDepth.HasValue
                ? (bitDepth.Value, interpretation.Value) : null;
        }

        private static ChromaReconstructionPlan CreateChromaPlan(DecodedStorageDescriptor source)
        {
            var storage = source.Storage;
            var subsampling = DecodedStorageIdentity.GetChromaSubsampling(storage);
            var bottomSited = source.ChromaLocation is ChromaLocation.BottomLeft or ChromaLocation.Bottom;
            return subsampling switch
            {
                (2, 2) => new(ChromaReconstructionPolicy.Nearest420Sample, 2, 2, bottomSited),
                (2, 1) => new(ChromaReconstructionPolicy.Nearest422Sample, 2, 1),
                (1, 1) => new(ChromaReconstructionPolicy.Nearest444Sample, 1, 1),
                _ => new(ChromaReconstructionPolicy.None, 1, 1),
            };
        }

        private static RangeExpansionPlan CreateRangePlan(int bitDepth, DecodedColorRange range) =>
            (bitDepth, range) switch
            {
                (8, DecodedColorRange.Limited) => new(16, 219, 128, 224),
                (8, DecodedColorRange.Full) => new(0, 255, 128, 255),
                (10, DecodedColorRange.Limited) => new(64, 876, 512, 896),
                (10, DecodedColorRange.Full) => new(0, 1023, 512, 1023),
                (12, DecodedColorRange.Limited) => new(256, 3504, 2048, 3584),
                (12, DecodedColorRange.Full) => new(0, 4095, 2048, 4095),
                _ => throw new InvalidOperationException("The validated range plan is unavailable."),
            };

        private static MatrixDecodePlan CreateMatrixPlan(DecodedColorMatrix matrix) => matrix switch
        {
            DecodedColorMatrix.Bt709Ncl => new(MatrixDecodePolicy.Bt709Ncl, 0.2126, 0.0722, 0.7152),
            DecodedColorMatrix.Bt2020Ncl => new(MatrixDecodePolicy.Bt2020Ncl, 0.2627, 0.0593, 0.6780),
            DecodedColorMatrix.Bt601 => new(MatrixDecodePolicy.Bt601, 0.299, 0.114, 0.587),
            DecodedColorMatrix.IdentityRgb => new(MatrixDecodePolicy.IdentityRgb, 0, 0, 0),
            _ => throw new InvalidOperationException("The validated matrix decode plan is unavailable."),
        };

        private static CanonicalPlanFailure ValidateColor(ResolvedSourceColor sourceColor)
        {
            var supportedColorPair = (sourceColor.Primaries, sourceColor.Matrix) is
                (DecodedColorPrimaries.Bt709, DecodedColorMatrix.Bt709Ncl)
                or (DecodedColorPrimaries.Bt709, DecodedColorMatrix.IdentityRgb)
                or (DecodedColorPrimaries.Bt2020, DecodedColorMatrix.Bt2020Ncl)
                or (DecodedColorPrimaries.Bt2020, DecodedColorMatrix.IdentityRgb)
                or (DecodedColorPrimaries.Smpte170M, DecodedColorMatrix.Bt601)
                or (DecodedColorPrimaries.Smpte170M, DecodedColorMatrix.IdentityRgb)
                or (DecodedColorPrimaries.Bt470Bg, DecodedColorMatrix.Bt601)
                or (DecodedColorPrimaries.Bt470Bg, DecodedColorMatrix.IdentityRgb);
            if (!supportedColorPair
                || sourceColor.Transfer is not (DecodedColorTransfer.Bt709
                    or DecodedColorTransfer.Pq or DecodedColorTransfer.Hlg
                    or DecodedColorTransfer.Smpte170M or DecodedColorTransfer.Srgb)
                || sourceColor.Transfer == DecodedColorTransfer.Srgb && sourceColor.Primaries != DecodedColorPrimaries.Bt709
                || sourceColor.Primaries is DecodedColorPrimaries.Smpte170M or DecodedColorPrimaries.Bt470Bg
                    && sourceColor.Transfer != DecodedColorTransfer.Smpte170M
                || (sourceColor.Range != DecodedColorRange.Limited
                    && sourceColor.Range != DecodedColorRange.Full))
            {
                return CanonicalPlanFailure.UnsupportedColorMetadata;
            }

            return CanonicalPlanFailure.None;
        }

        private static CanonicalPlanFailure ValidateCombination(
            DecodedStorageDescriptor source,
            ResolvedSourceColor sourceColor)
        {
            if (!sourceColor.IsOpaque && DecodedStorageIdentity.GetStraightAlphaBitDepth(source.Storage) == 0)
            {
                return CanonicalPlanFailure.UnsupportedAlpha;
            }

            if (DecodedStorageIdentity.GetColorFamily(source.Storage) == DecodedColorFamily.Rgb)
            {
                return sourceColor.Matrix == DecodedColorMatrix.IdentityRgb
                    ? CanonicalPlanFailure.None : CanonicalPlanFailure.UnsupportedColorMetadata;
            }

            return sourceColor.Matrix == (sourceColor.Primaries switch
            {
                DecodedColorPrimaries.Bt709 => DecodedColorMatrix.Bt709Ncl,
                DecodedColorPrimaries.Bt2020 => DecodedColorMatrix.Bt2020Ncl,
                _ => DecodedColorMatrix.Bt601,
            })
                ? CanonicalPlanFailure.None
                : CanonicalPlanFailure.UnsupportedColorMetadata;
        }
    }
}

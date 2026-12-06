using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    internal enum RgbLuminanceState
    {
        RelativeWhite = 1, Absolute
    }
    internal enum HlgOotfRequirement
    {
        NotApplicable = 1, Required
    }

    /// <summary>現在の画素の座標系です。伝達関数が恒等で OOTF が不要なら、絶対値の UnitNits は線形値の実際のスケールです。
    /// それ以外は、逆伝達、スケール、必要な HLG OOTF を適用した後の正規化単位になります。
    /// 符号化された PQ／HLG のコード値に UnitNits を直接掛けても輝度には変換できません。</summary>
    internal sealed record RgbColorSemantics
    {
        public RgbColorSemantics(EffectReferenceKind referenceKind, RgbLuminanceState luminance,
            bool hasIdentityTransfer, HlgOotfRequirement hlgOotf = HlgOotfRequirement.NotApplicable)
        {
            if (!Enum.IsDefined(referenceKind) || referenceKind == EffectReferenceKind.OpaqueLegacyCodeValue ||
                !Enum.IsDefined(luminance) || !Enum.IsDefined(hlgOotf) ||
                hlgOotf == HlgOotfRequirement.Required && referenceKind != EffectReferenceKind.SceneReferred)
            {
                throw new ArgumentException("rgb-frame-semantics-unsupported");
            }

            ReferenceKind = referenceKind;
            Luminance = luminance;
            HasIdentityTransfer = hasIdentityTransfer;
            HlgOotf = hlgOotf;
        }
        public EffectReferenceKind ReferenceKind
        {
            get;
        }
        public RgbLuminanceState Luminance
        {
            get;
        }
        /// <summary>スカラーの伝達関数が恒等であると確認済みです。スケール、行列、OOTF を省略できるかは別に判定します。</summary>
        public bool HasIdentityTransfer
        {
            get;
        }
        public HlgOotfRequirement HlgOotf
        {
            get;
        }
    }

    /// <summary>オプションの汎用 RGB 契約です。既存の Canonical と ICC 画像の契約は、
    /// 引き続きそれぞれの処理段階、ID、検証規則に従います。</summary>
    internal static class RgbFrameContract
    {
        public const string ContractId = "ymm4-rgb-frame-v2";
        public static bool IsStage(FrameStage stage) => stage is FrameStage.SourceRgb or
            FrameStage.ProcessedRgb or FrameStage.WorkingRgb or FrameStage.RequestedRgb;

        internal static void Validate(FrameStage stage, PixelEncoding pixels, ColorEncoding encoding,
            PixelFormat format, DrawPrecision precision, RgbColorSemantics semantics)
        {
            ArgumentNullException.ThrowIfNull(pixels);
            ArgumentNullException.ThrowIfNull(encoding);
            ArgumentNullException.ThrowIfNull(semantics);
            if (!IsStage(stage) || pixels.Matrix != ColorMatrix.IdentityRgb || pixels.Range != ColorRange.FloatUnbounded ||
                pixels.RejectsNonFinite || !pixels.AllowsNegative || !pixels.AllowsOverRange || pixels.Alpha == AlphaMode.Opaque ||
                format != PixelFormat.Rgba32Float || precision != DrawPrecision.Float32)
            {
                throw new ArgumentException("rgb-frame-format-unsupported");
            }

            if (semantics.Luminance == RgbLuminanceState.RelativeWhite
                    ? pixels.UnitNits is not null || pixels.ReferenceWhite != 1 || stage is FrameStage.WorkingRgb or FrameStage.RequestedRgb
                    : pixels.UnitNits is null)
            {
                throw new ArgumentException("rgb-frame-luminance-unresolved");
            }

            if (pixels.Transfer != ColorTransfer.DefinitionBased && semantics.HasIdentityTransfer != (pixels.Transfer == ColorTransfer.Linear))
            {
                throw new ArgumentException("rgb-frame-transfer-state-mismatch");
            }

            var hlg = semantics.HlgOotf == HlgOotfRequirement.Required;
            if (hlg && (pixels.Transfer is not (ColorTransfer.Hlg or ColorTransfer.DefinitionBased) ||
                    encoding.Parameters.HlgPeakNits is null || encoding.Parameters.HlgSystemGamma is null || semantics.Luminance != RgbLuminanceState.Absolute) ||
                !hlg && (pixels.Transfer == ColorTransfer.Hlg || encoding.Parameters.HlgPeakNits is not null || encoding.Parameters.HlgSystemGamma is not null) ||
                pixels.Transfer == ColorTransfer.Pq && (semantics.Luminance != RgbLuminanceState.Absolute || semantics.ReferenceKind != EffectReferenceKind.DisplayReferred))
            {
                throw new ArgumentException("rgb-frame-hlg-or-pq-meaning-mismatch");
            }

            if (encoding.IsCanonical && (pixels.Primaries != ColorPrimaries.Bt2020 || pixels.Transfer != ColorTransfer.Linear ||
                pixels.UnitNits != 100 || pixels.ReferenceWhite != 100 ||
                semantics.ReferenceKind != EffectReferenceKind.DisplayReferred))
            {
                throw new ArgumentException("rgb-frame-canonical-meaning-mismatch");
            }
        }
    }
}

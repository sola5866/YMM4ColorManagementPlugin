using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>数値計画と同じ色定義から、フレームの画素表現と輝度の意味を求めます。</summary>
    internal static class RgbFrameDescriptionResolver
    {
        /// <summary>検証済みの RGB 記述と、その記述が参照する定義を保持します。画素や ICC の検証はフレームを発行する側が担当します。</summary>
        public static RgbColorDescription Freeze(IColorDefinitionView definitions, ColorEncoding encoding,
            PixelEncoding pixels, RgbColorSemantics semantics)
        {
            ArgumentNullException.ThrowIfNull(definitions);
            ArgumentNullException.ThrowIfNull(encoding);
            var reference = encoding.Definition ?? SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog);
            var snapshot = BorrowedColorDefinitionSnapshot.Capture(definitions, reference);
            return new(encoding, pixels, semantics, snapshot);
        }

        /// <summary>定義が不変ビューに固定済みの RGB 記述を、JSON の再解析や計画の再作成を省いて照合します。</summary>
        internal static bool HasSameFrozenColor(RgbColorDescription actual, RgbColorDescription expected)
        {
            ArgumentNullException.ThrowIfNull(actual);
            ArgumentNullException.ThrowIfNull(expected);
            if (!actual.Encoding.Equals(expected.Encoding)
                || actual.Pixels != expected.Pixels
                || actual.Semantics != expected.Semantics
                || actual.Definitions is not ColorDefinitionView actualView
                || expected.Definitions is not ColorDefinitionView expectedView)
            {
                return false;
            }

            var root = expected.Encoding.Definition ?? SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog);
            // ルートのダイジェストから参照先も特定できる。双方のビューが全参照先を解決できることを確かめる。
            _ = actualView.ResolveDependencies(root);
            if (!ReferenceEquals(actualView, expectedView))
            {
                _ = expectedView.ResolveDependencies(root);
            }

            return true;
        }

        public static (PixelEncoding Pixels, RgbColorSemantics Semantics) Create(IColorDefinitionView definitions,
            ColorEncoding encoding, EffectReferenceKind referenceKind, RgbLuminanceState luminance,
            double referenceWhite, double nominalPeak, AlphaMode alpha = AlphaMode.Premultiplied, bool requireInverse = false)
        {
            ArgumentNullException.ThrowIfNull(encoding);
            if (!Enum.IsDefined(referenceKind) || referenceKind == EffectReferenceKind.OpaqueLegacyCodeValue || !Enum.IsDefined(luminance))
            {
                throw new ArgumentException("rgb-definition-meaning-unsupported");
            }

            var reference = encoding.Definition ?? SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog);
            var snapshot = definitions as ColorDefinitionView ?? BorrowedColorDefinitionSnapshot.Capture(definitions, reference);
            var plan = ColorEncodingCompiler.Compile(snapshot, reference, encoding.Parameters, requireInverse);
            return CreatePrepared(snapshot, encoding, plan, referenceKind, luminance, referenceWhite, nominalPeak, alpha);
        }
        internal static (PixelEncoding Pixels, RgbColorSemantics Semantics) CreatePrepared(ColorDefinitionView snapshot,
            ColorEncoding encoding, ColorEncodingPlan plan, EffectReferenceKind referenceKind, RgbLuminanceState luminance,
            double referenceWhite, double nominalPeak, AlphaMode alpha)
        {
            if (!Enum.IsDefined(referenceKind) || referenceKind == EffectReferenceKind.OpaqueLegacyCodeValue || !Enum.IsDefined(luminance))
            {
                throw new ArgumentException("rgb-definition-meaning-unsupported");
            }

            var reference = encoding.Definition ?? SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog);
            var root = TypedColorDefinition.Read(snapshot.Resolve(reference));
            // テーブルの出力は相対白として扱う。式による伝達関数は定義から単位を読む。
            var unit = ColorLinearUnit.RelativeWhite;
            double? sceneUnit = null;
            TransferDefinition? transfer = null;
            if (root is EncodingDefinition rgb)
            {
                var typed = TypedColorDefinition.Read(snapshot.Resolve(rgb.Transfer));
                transfer = typed as TransferDefinition;
                if (transfer is not null)
                {
                    unit = transfer.Unit;
                    sceneUnit = transfer.SceneUnitNits;
                }
                else if (typed is not CurveTableDefinition)
                {
                    throw new InvalidDataException("rgb-definition-transfer-unsupported");
                }
            }
            else
            {
                throw new InvalidDataException("rgb-definition-required");
            }

            var hlg = plan.Transfer.Hlg;
            var scalarIdentity = Identity(plan.Transfer.Red) && Identity(plan.Transfer.Green) && Identity(plan.Transfer.Blue);
            var builtIn = SharedColorPresetCatalog.GetBuiltIn();
            var pq = transfer is not null && transfer.Source.Digest == builtIn.Documents["pq"].Digest;
            // PQ は表示基準、シーン相対の伝達関数はシーン基準として扱う。
            // HLG OOTF を使う場合は、ピークとガンマの明示値を要求する。
            if ((pq && referenceKind != EffectReferenceKind.DisplayReferred)
                || (unit == ColorLinearUnit.SceneRelative && referenceKind != EffectReferenceKind.SceneReferred)
                || (luminance == RgbLuminanceState.RelativeWhite
                    && (unit != ColorLinearUnit.RelativeWhite || hlg is not null || referenceWhite != 1))
                || (hlg is not null
                    && (encoding.Parameters.HlgPeakNits is null
                        || encoding.Parameters.HlgSystemGamma is null
                        || nominalPeak != encoding.Parameters.HlgPeakNits
                        || referenceKind != EffectReferenceKind.SceneReferred)))
            {
                throw new InvalidDataException("rgb-definition-luminance-or-vector-mismatch");
            }

            // 相対白では nit 単位を持たない。線形の絶対輝度は定義の単位を使い、それ以外は復号後の 100 nit 単位を記述する。
            double? actualUnit = luminance == RgbLuminanceState.RelativeWhite ? null :
                scalarIdentity && hlg is null ? unit switch
                {
                    ColorLinearUnit.RelativeWhite => encoding.Parameters.SdrWhiteNits,
                    ColorLinearUnit.AbsoluteNits => 1,
                    ColorLinearUnit.SceneRelative => encoding.Parameters.SceneUnitNits ?? sceneUnit,
                    _ => throw new InvalidDataException("rgb-linear-unit-unavailable")
                } : 100;
            var semantics = new RgbColorSemantics(referenceKind, luminance, scalarIdentity,
                hlg is null ? HlgOotfRequirement.NotApplicable : HlgOotfRequirement.Required);
            if (encoding.IsCanonical && (referenceKind != EffectReferenceKind.DisplayReferred || luminance != RgbLuminanceState.Absolute || referenceWhite != 100))
            {
                throw new InvalidDataException("rgb-canonical-meaning-mismatch");
            }

            var pixels = new PixelEncoding(encoding.IsCanonical ? ColorPrimaries.Bt2020 : ColorPrimaries.DefinitionBased,
                encoding.IsCanonical ? ColorTransfer.Linear : ColorTransfer.DefinitionBased, ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded,
                referenceWhite, nominalPeak, actualUnit, alpha, true, true, false);
            return (pixels, semantics);
        }
        public static bool Matches(IColorDefinitionView definitions, ColorEncoding encoding, PixelEncoding pixels,
            RgbColorSemantics semantics, bool requireInverse = false)
        {
            var expected = Create(definitions, encoding, semantics.ReferenceKind, semantics.Luminance,
                pixels.ReferenceWhite, pixels.NominalPeak, pixels.Alpha, requireInverse);
            return pixels == expected.Pixels && semantics == expected.Semantics;
        }
        private static bool Identity(ChannelCurvePlan curve) => curve.Kind == ChannelCurveKind.Identity ||
            curve.Kind == ChannelCurveKind.ScalarAst && curve.DecodeAst?.Op == "x" ||
            curve.Kind == ChannelCurveKind.Gamma && curve.Gamma == 1 ||
            curve.Kind == ChannelCurveKind.Parametric && curve.ParametricType == 0 && curve.Parameters[0] == 1;
    }
}

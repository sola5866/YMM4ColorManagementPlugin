using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>不変の数値計画と、それを作る際に確定した RGB の色定義を組にして保持します。</summary>
    internal sealed class ResolvedRgbEncodingPlan
    {
        private readonly ColorDefinitionView definitions;
        private readonly ColorEncoding encoding;
        private readonly TransformPrimaries primaries;
        private RgbColorDescription? displayDescription;
        private RgbColorDescription? sceneDescription;
        private ResolvedRgbEncodingPlan(ColorEncodingPlan plan, PixelEncoding description, ColorDefinitionView definitions, ColorEncoding encoding,
            TransformPrimaries primaries)
        {
            Plan = plan;
            Description = description;
            this.definitions = definitions;
            this.encoding = encoding;
            this.primaries = primaries;
        }
        public ColorEncodingPlan Plan
        {
            get;
        }
        /// <summary>互換経路が使う、線形値 1 を 100 nit とする実行用の記述です。</summary>
        public PixelEncoding Description
        {
            get;
        }
        /// <summary>確定済みの定義と計画から、フレーム公開に必要な実画素の表現と輝度の意味を求めます。</summary>
        public (PixelEncoding Pixels, RgbColorSemantics Semantics) DescribeActual(EffectReferenceKind referenceKind,
            RgbLuminanceState luminance = RgbLuminanceState.Absolute, AlphaMode alpha = AlphaMode.Premultiplied)
            => RgbFrameDescriptionResolver.CreatePrepared(definitions, encoding, Plan, referenceKind, luminance,
                Description.ReferenceWhite, Description.NominalPeak, alpha);

        /// <summary>解決済みの数値計画から、画素を解釈するための色情報を作ります。</summary>
        public ResolvedRgbColor DescribeResolved(EffectReferenceKind referenceKind,
            RgbLuminanceState luminance = RgbLuminanceState.Absolute, AlphaMode alpha = AlphaMode.Premultiplied)
        {
            var (pixels, semantics) = DescribeActual(referenceKind, luminance, alpha);
            return new(primaries, Plan, pixels, semantics);
        }
        // フレーム公開には保持済みの定義を渡す。呼び出し元の参照先を調べ直す必要はない。
        internal RgbColorDescription FreezeActual(EffectReferenceKind referenceKind)
        {
            ref var slot = ref (referenceKind == EffectReferenceKind.SceneReferred ? ref sceneDescription : ref displayDescription);
            if (referenceKind is not (EffectReferenceKind.SceneReferred or EffectReferenceKind.DisplayReferred))
            {
                throw new ArgumentOutOfRangeException(nameof(referenceKind));
            }

            if (Volatile.Read(ref slot) is { } current)
            {
                return current;
            }

            var resolved = DescribeResolved(referenceKind);
            var description = new RgbColorDescription(encoding, resolved.Pixels, resolved.Semantics, definitions, resolved);
            return Interlocked.CompareExchange(ref slot, description, null) ?? description;
        }
        /// <summary>明示された基準白とピーク輝度を使い、同じ定義のスナップショットから記述と数値計画を作ります。</summary>
        public static ResolvedRgbEncodingPlan Create(IColorDefinitionView view, EncodingReference reference, EncodingParameters parameters,
            double referenceWhiteNits, double nominalPeakNits, bool requireInverse = false)
        {
            ArgumentNullException.ThrowIfNull(view);
            ArgumentNullException.ThrowIfNull(reference);
            ArgumentNullException.ThrowIfNull(parameters);

            var snapshot = BorrowedColorDefinitionSnapshot.Capture(view, reference);
            var definition = TypedColorDefinition.Read(snapshot.Resolve(reference));
            if (definition is not EncodingDefinition rgb
                || TypedColorDefinition.Read(snapshot.Resolve(rgb.Primaries)) is not RgbPrimariesDefinition primaries)
            {
                throw new InvalidDataException("rgb-definition-required");
            }

            var transfer = TypedColorDefinition.Read(snapshot.Resolve(rgb.Transfer));
            bool relative = transfer is CurveTableDefinition || transfer is TransferDefinition { Unit: ColorLinearUnit.RelativeWhite };
            // 相対白は、記述に載せる輝度と復号時に掛ける基準白を一致させる必要がある。
            if (relative && referenceWhiteNits != parameters.SdrWhiteNits)
            {
                throw new ArgumentException("Relative RGB execution white differs from its numerical preparation.");
            }

            var plan = ColorEncodingCompiler.Compile(snapshot, reference, parameters, requireInverse);
            return new(plan, new(ColorPrimaries.DefinitionBased, ColorTransfer.DefinitionBased, ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded,
                referenceWhiteNits, nominalPeakNits, 100, AlphaMode.Premultiplied,
                !plan.Transfer.RejectOutsideDomain || plan.Transfer.DomainMinimum < 0,
                !plan.Transfer.RejectOutsideDomain || plan.Transfer.DomainMaximum > 1, true), snapshot, new(reference, parameters), primaries.Primaries);
        }
        public static ResolvedRgbEncodingPlan CreateStandard(string id, EncodingParameters? parameters = null)
        {
            parameters ??= new();
            var (primaries, transfer) = id switch
            {
                "bt709-d65-srgb" => (ColorPrimaries.Bt709, ColorTransfer.Srgb),
                "bt709-d65-bt709" => (ColorPrimaries.Bt709, ColorTransfer.Bt709),
                "bt2020-d65-pq" => (ColorPrimaries.Bt2020, ColorTransfer.Pq),
                "bt2020-d65-hlg" => (ColorPrimaries.Bt2020, ColorTransfer.Hlg),
                _ => throw new NotSupportedException("Standard RGB execution interpretation is not available for this definition.")
            };
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            var reference = catalog.GetDocument(id).Reference(DefinitionScope.Catalog);
            var snapshot = BorrowedColorDefinitionSnapshot.Capture(new ColorDefinitionView(catalog), reference);
            var plan = ColorEncodingCompiler.Compile(snapshot, reference, parameters);
            var peak = transfer == ColorTransfer.Pq ? 10000 : transfer == ColorTransfer.Hlg ? plan.Transfer.Hlg!.PeakNits : parameters.SdrWhiteNits;
            // HDR の互換経路は線形値 1 を 100 nit とする。HLG OOTF のピークは別の計算条件として渡す。
            var white = transfer is ColorTransfer.Hlg or ColorTransfer.Pq ? 100 : parameters.SdrWhiteNits;
            var rgb = (EncodingDefinition)TypedColorDefinition.Read(snapshot.Resolve(reference));
            var chromaticities = (RgbPrimariesDefinition)TypedColorDefinition.Read(snapshot.Resolve(rgb.Primaries));
            return new(plan, new(primaries, transfer, ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded, white, peak, 100, AlphaMode.Premultiplied, true, true, true),
                snapshot, new(reference, parameters), chromaticities.Primaries);
        }
    }
}

using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Text.Json;
using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Icc;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>素材の RGB 記述を検証し、配置後の RGB 記述を作ります。</summary>
    internal static class SourceRgbDescriptionResolver
    {
        private static readonly ConditionalWeakTable<SourceRgbDescription, ColorDefinitionView> sourceViews = new();
        private static readonly ColorDefinitionView builtInView = new(SharedColorPresetCatalog.GetBuiltIn(),
            new(DefinitionScope.Item, []));
        private static readonly ConcurrentDictionary<(ColorPrimaries Primaries, ColorTransfer Transfer), RgbColorDescription> videoColors = new();

        /// <summary>
        /// 相対白の素材をプロジェクトの SDR 基準白に結び付け、配置後の RGB 記述を返します。
        /// 画素の符号値を維持し、基準白は後段の数値変換で一度だけ適用します。
        /// </summary>
        /// <param name="white">プロジェクトの SDR 基準白です。単位は nit です。</param>
        public static EffectColorDescription BindPlacement(SourceRgbDescription source, double white)
            => BindPlacement(source, white, cache: null);

        internal static EffectColorDescription BindPlacement(
            SourceRgbDescription source, double white, ColorEncodingPlanCache? cache)
        {
            Validate(source, cache);
            if (!double.IsFinite(white) || white <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(white));
            }

            var usesRelativeWhite = source.Semantics.Luminance == RgbLuminanceState.RelativeWhite;
            var parameters = source.Encoding.Parameters;
            var encoding = usesRelativeWhite
                ? new ColorEncoding(source.Encoding.Definition!, new EncodingParameters(
                    sdrWhiteNits: white,
                    transferParameters: parameters.TransferParameters,
                    sceneUnitNits: parameters.SceneUnitNits,
                    hlgPeakNits: parameters.HlgPeakNits,
                    hlgSystemGamma: parameters.HlgSystemGamma))
                : source.Encoding;
            var referenceWhiteNits = usesRelativeWhite ? white : source.Pixels.ReferenceWhite;
            var nominalPeakNits = usesRelativeWhite ? source.Pixels.NominalPeak * white : source.Pixels.NominalPeak;

            var referenceKind = source.Semantics.ReferenceKind;
            var semantics = new ManagedEffectProcessingSemantics(referenceKind, referenceWhiteNits, nominalPeakNits);
            var view = View(source);
            var actual = cache?.DescribeRgb(
                view, encoding, referenceKind, RgbLuminanceState.Absolute, referenceWhiteNits, nominalPeakNits, source.Pixels.Alpha)
                ?? RgbFrameDescriptionResolver.Create(
                    view, encoding, referenceKind, RgbLuminanceState.Absolute, referenceWhiteNits, nominalPeakNits, source.Pixels.Alpha);
            var target = new EffectColorTarget(encoding, semantics);
            var description = cache is not null
                ? cache.Describe(view, target, requireInverse: false, actual: actual.Pixels)
                : EffectColorDescriptionResolver.Describe(view, target,
                    ResolvedRgbEncodingPlan.Create(view, encoding.Definition!, encoding.Parameters, referenceWhiteNits, nominalPeakNits),
                    actual.Pixels);

            return description with
            {
                RgbSemantics = actual.Semantics,
                Definitions = source.Definitions
            };
        }

        /// <summary>組み込み定義と、素材が持つアイテムスコープの定義を合わせて参照ビューを作ります。</summary>
        public static IColorDefinitionView View(SourceRgbDescription value)
        {
            ArgumentNullException.ThrowIfNull(value);
            return value.Definitions.Count == 0 ? builtInView : sourceViews.GetValue(value, CreateSourceView);
        }

        private static ColorDefinitionView CreateSourceView(SourceRgbDescription value)
        {
            var item = new ColorDefinitionCatalog(DefinitionScope.Item, value.Definitions
                .Where(x => x.Reference.Scope == DefinitionScope.Item)
                .Select(x =>
                {
                    var document = ColorDefinitionDocument.Read(x.Json);
                    if (document.Reference(DefinitionScope.Item) != x.Reference)
                    {
                        throw new InvalidDataException("source-rgb-definition-digest");
                    }

                    _ = TypedColorDefinition.Read(document);
                    return document;
                }));
            if (value.Definitions.Any(x => x.Reference.Scope != DefinitionScope.Item))
            {
                throw new InvalidDataException("source-rgb-item-definitions-required");
            }

            return new ColorDefinitionView(SharedColorPresetCatalog.GetBuiltIn(), item);
        }
        public static void Validate(SourceRgbDescription value)
            => Validate(value, null);
        internal static void Validate(SourceRgbDescription value, ColorEncodingPlanCache? cache)
        {
            ArgumentNullException.ThrowIfNull(value);
            var view = View(value);
            if (!(cache?.MatchesRgb(view, value.Encoding, value.Pixels, value.Semantics)
                ?? RgbFrameDescriptionResolver.Matches(view, value.Encoding, value.Pixels, value.Semantics)))
            {
                throw new InvalidDataException("source-rgb-description-mismatch");
            }
        }
        // ICC 付き素材は変換後の線形 BT.2020 を照合する。元の ICC は静止画の入力側が保持する。
        internal static void ValidateImageFacts(SourceRgbDescription value, OriginalImageDescription original)
        {
            Validate(value);
            var id = original.SourceColor.Kind == OriginalImageColorKind.EmbeddedIcc ? "bt2020-d65-linear" : "bt709-d65-srgb";
            var encoding = new ColorEncoding(SharedColorPresetCatalog.GetBuiltIn().GetDocument(id).Reference(DefinitionScope.Catalog), new());
            if (!value.Encoding.Equals(encoding) || value.Definitions.Count != 0
                || original.SourceColor.Kind == OriginalImageColorKind.EmbeddedIcc && original.OriginalGray
                || original.SourceColor.Kind == OriginalImageColorKind.AssumedSrgb && !encoding.Equals(original.SourceColor.SrgbEncoding)
                || value.Semantics.Luminance != RgbLuminanceState.RelativeWhite || value.Semantics.ReferenceKind != EffectReferenceKind.DisplayReferred
                || value.Pixels.NominalPeak != 1 || original.SourceColor.Kind == OriginalImageColorKind.AssumedSrgb && original.Model != ImageDeviceColorModel.Rgb)
            {
                throw new InvalidDataException("original-image-completed-description-mismatch");
            }
        }
        /// <summary>復号済み動画の原色と伝達関数から、配置前の RGB 記述とその色定義を確定します。</summary>
        public static RgbColorDescription CreateVideo(ColorPrimaries primaries, ColorTransfer transfer)
            => videoColors.GetOrAdd((primaries, transfer), static value => PrepareVideoColor(value.Primaries, value.Transfer));

        private static RgbColorDescription PrepareVideoColor(ColorPrimaries primaries, ColorTransfer transfer)
        {
            var gamut = primaries switch
            {
                ColorPrimaries.Bt709 => "bt709-d65",
                ColorPrimaries.Bt2020 => "bt2020-d65",
                ColorPrimaries.Smpte170M => "smpte170m-d65",
                ColorPrimaries.Bt470Bg => "bt470bg-d65",
                _ => throw new NotSupportedException("source-rgb-video-primaries")
            };
            // SDR の映像用タグは表示基準のガンマ 2.4、明示された sRGB は sRGB の伝達関数を使う。
            var curve = transfer switch
            {
                ColorTransfer.Pq => "pq",
                ColorTransfer.Hlg => "hlg",
                ColorTransfer.Bt709 or ColorTransfer.Smpte170M => "gamma-2.4",
                ColorTransfer.Srgb when primaries == ColorPrimaries.Bt709 => "srgb",
                _ => throw new NotSupportedException("source-rgb-video-transfer")
            };

            var encoding = new ColorEncoding(SharedColorPresetCatalog.ResolveEncoding(gamut, curve),
                new(100, hlgPeakNits: curve == "hlg" ? 1000 : null, hlgSystemGamma: curve == "hlg" ? 1.2 : null));
            var reference = encoding.Definition!;
            var view = BorrowedColorDefinitionSnapshot.Capture(builtInView, reference);
            var plan = ColorEncodingCompiler.Compile(view, reference, encoding.Parameters);
            var definition = (EncodingDefinition)TypedColorDefinition.Read(view.Resolve(reference));
            var primaryValues = (RgbPrimariesDefinition)TypedColorDefinition.Read(view.Resolve(definition.Primaries));
            var kind = curve == "hlg" ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred;
            var luminance = curve is "pq" or "hlg" ? RgbLuminanceState.Absolute : RgbLuminanceState.RelativeWhite;
            // SDR は相対白の 1 を使う。PQ と HLG には配置前から絶対輝度の条件を付ける。
            var white = curve is "pq" or "hlg" ? 100 : 1;
            var peak = curve == "pq" ? 10000 : curve == "hlg" ? 1000 : 1;
            var description = RgbFrameDescriptionResolver.CreatePrepared(view, encoding, plan, kind, luminance, white, peak, AlphaMode.Premultiplied);
            return new(encoding, description.Pixels, description.Semantics, view,
                new(primaryValues.Primaries, plan, description.Pixels, description.Semantics));
        }
        internal static EffectColorDescription BindVideoPlacement(
            RgbColorDescription source, double white, ColorEncodingPlanCache? cache = null)
        {
            if (!double.IsFinite(white) || white <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(white));
            }

            var view = source.Definitions;
            var matchesSource = cache?.MatchesRgb(view, source.Encoding, source.Pixels, source.Semantics)
                ?? RgbFrameDescriptionResolver.Matches(view, source.Encoding, source.Pixels, source.Semantics);
            if (!matchesSource)
            {
                throw new InvalidDataException("source-rgb-description-mismatch");
            }

            var usesRelativeWhite = source.Semantics.Luminance == RgbLuminanceState.RelativeWhite;
            var parameters = source.Encoding.Parameters;
            var encoding = usesRelativeWhite
                ? new ColorEncoding(source.Encoding.Definition!, new EncodingParameters(
                    sdrWhiteNits: white,
                    transferParameters: parameters.TransferParameters,
                    sceneUnitNits: parameters.SceneUnitNits,
                    hlgPeakNits: parameters.HlgPeakNits,
                    hlgSystemGamma: parameters.HlgSystemGamma))
                : source.Encoding;
            var referenceWhiteNits = usesRelativeWhite ? white : source.Pixels.ReferenceWhite;
            var nominalPeakNits = usesRelativeWhite ? source.Pixels.NominalPeak * white : source.Pixels.NominalPeak;

            var referenceKind = source.Semantics.ReferenceKind;
            var semantics = new ManagedEffectProcessingSemantics(referenceKind, referenceWhiteNits, nominalPeakNits);
            var actual = cache?.DescribeRgb(
                view, encoding, referenceKind, RgbLuminanceState.Absolute, referenceWhiteNits, nominalPeakNits, source.Pixels.Alpha)
                ?? RgbFrameDescriptionResolver.Create(
                    view, encoding, referenceKind, RgbLuminanceState.Absolute, referenceWhiteNits, nominalPeakNits, source.Pixels.Alpha);
            var target = new EffectColorTarget(encoding, semantics);
            var description = cache is not null
                ? cache.Describe(view, target, requireInverse: false, actual: actual.Pixels)
                : EffectColorDescriptionResolver.Describe(view, target,
                    ResolvedRgbEncodingPlan.Create(view, encoding.Definition!, encoding.Parameters, referenceWhiteNits, nominalPeakNits),
                    actual.Pixels);

            return description with
            {
                RgbSemantics = actual.Semantics
            };
        }

        /// <summary>復号したフレームの RGB 記述と、入力要求に基づく原色・伝達関数・行列・レンジを照合します。</summary>
        internal static bool MatchesVideoFrame(ColorFrameInfo frame, VideoSourceColorInfo source,
            VideoInputResolutionRequest request, VideoInputSourceSignal attached, ColorEncodingPlanCache? cache = null)
            => VideoSourceColorValidation.TryValidate(source, request, out _)
                && MatchesAcceptedVideoColor(frame, source, request, attached, cache);

        /// <summary>タグを受付済みのフレームについて、復号後の RGB と接続時の色指定を照合します。</summary>
        internal static bool MatchesAcceptedVideoColor(ColorFrameInfo frame, VideoSourceColorInfo source,
            VideoInputResolutionRequest request, VideoInputSourceSignal attached, ColorEncodingPlanCache? cache)
        {
            if (!Enum.IsDefined(attached.Primaries)
                || !Enum.IsDefined(attached.Transfer)
                || !Enum.IsDefined(attached.Matrix)
                || !Enum.IsDefined(attached.Range)
                || attached.Primaries == ColorPrimaries.DefinitionBased
                || attached.Transfer == ColorTransfer.DefinitionBased)
            {
                return false;
            }

            try
            {
                var expected = CreateVideo(source.Primaries.Effective, source.Transfer.Effective);
                var color = frame.Color;
                if (!expected.Encoding.Equals(color.Encoding)
                    || expected.Pixels != color.Pixels
                    || expected.Semantics != color.Semantics
                    || !(cache?.MatchesRgb(color.Definitions, color.Encoding, color.Pixels, color.Semantics)
                        ?? RgbFrameDescriptionResolver.Matches(color.Definitions, color.Encoding, color.Pixels, color.Semantics)))
                {
                    return false;
                }

                return Axis(attached.Primaries, source.Primaries, request.OverridePrimaries)
                    && Axis(attached.Transfer, source.Transfer, request.OverrideTransfer)
                    && Axis(attached.Matrix, source.Matrix, request.OverrideMatrix)
                    && Axis(attached.Range, source.Range, request.OverrideRange);
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or NotSupportedException or KeyNotFoundException)
            {
                return false;
            }

            // 代替値は入力側の判定を使う。明示指定がある場合は実効値と指定の由来を照合する。
            bool Axis<T>(T attachedAxis, VideoColorAxis<T> axis, T specified) where T : struct, Enum
            {
                if (axis.Provenance == SourceColorAxisProvenance.AssumedFallback)
                {
                    return true;
                }

                var equality = EqualityComparer<T>.Default;
                if (request.AssignmentMode == InputColorAssignmentMode.Override && !equality.Equals(specified, default))
                {
                    return equality.Equals(axis.Effective, specified) && axis.Provenance == SourceColorAxisProvenance.UserOverride;
                }

                return equality.Equals(attachedAxis, default) || equality.Equals(attachedAxis, axis.Effective);
            }
        }

    }
}

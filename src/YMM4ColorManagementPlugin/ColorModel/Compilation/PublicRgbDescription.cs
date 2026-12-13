using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>受理済みの画素の色を、公開SDKの値として取得します。</summary>
    internal static class PublicRgbDescription
    {
        private sealed record Description(ColorSpace? Space);
        private static readonly ConditionalWeakTable<RgbColorDescription, Description> descriptions = new();
        internal static ColorSpace? TryDescribe(ResolvedRgbColor description)
        {
            var plan = description.Plan;
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            if (plan.Encoding.Scope == DefinitionScope.Catalog && catalog.TryGetDocument(plan.Encoding.Id, out var document) &&
                document.Digest == plan.Encoding.Digest)
            {
                var encoding = ColorEncoding.FromProgram(plan);
                return TryDescribe(new RgbColorDescription(encoding, description.Pixels, description.Semantics, new ColorDefinitionView(catalog)));
            }

            // ICC を適用した原画など、個別定義でも原色と線形の意味が確定している画像を表現できる。
            var meaning = description.Semantics;
            if (!meaning.HasIdentityTransfer || meaning.HlgOotf != HlgOotfRequirement.NotApplicable)
            {
                return null;
            }
            var xy = description.Primaries;
            var gamut = new RgbGamut(RgbPrimaries.FromXy(Xy(xy.Red), Xy(xy.Green), Xy(xy.Blue)), new WhitePoint(Xy(xy.White)));
            if (meaning.Luminance == RgbLuminanceState.RelativeWhite)
            {
                return ColorSpace.Rgb(gamut, TransferFunction.Linear, LuminanceDefinition.RelativeWhite);
            }
            return description.Pixels.UnitNits is { } unit
                ? ColorSpace.Rgb(gamut, TransferFunction.Linear, LuminanceDefinition.Absolute(description.Pixels.ReferenceWhite, unit))
                : null;
        }

        // 発行済み RGB 記述は定義スナップショットを所有する。同じ記述を読むたびに定義を解析しない。
        internal static ColorSpace? TryDescribe(RgbColorDescription description)
            => descriptions.GetValue(description, static value => new(DescribeCore(value))).Space;

        private static ColorSpace? DescribeCore(RgbColorDescription description)
        {
            var presets = SharedColorPresetCatalog.GetBuiltIn();
            var root = description.Encoding.Definition ?? presets.GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog);
            var definitions = description.Definitions as ColorDefinitionView ??
                BorrowedColorDefinitionSnapshot.Capture(description.Definitions, root);
            if (TypedColorDefinition.Read(definitions.Resolve(root)) is not EncodingDefinition encoding ||
                TypedColorDefinition.Read(definitions.Resolve(encoding.Primaries)) is not RgbPrimariesDefinition rgb ||
                TypedColorDefinition.Read(definitions.Resolve(encoding.Transfer)) is not TransferDefinition transfer)
            {
                return null;
            }

            var primaries = rgb.Primaries;
            var gamut = new RgbGamut(RgbPrimaries.FromXy(Xy(primaries.Red), Xy(primaries.Green), Xy(primaries.Blue)),
                new WhitePoint(Xy(primaries.White)));
            var parameters = description.Encoding.Parameters;
            if (!transfer.HasInverse || transfer.Extension == ScalarExtensionPolicy.Reject)
            {
                return null;
            }

            return transfer.Kind switch
            {
                TransferFunctionKind.Sampled when transfer.SampledTransfer is { } sampled => Describe(sampled),
                TransferFunctionKind.Linear => Describe(TransferFunction.Linear),
                TransferFunctionKind.Srgb => Describe(TransferFunction.Srgb),
                TransferFunctionKind.Bt709 => Describe(TransferFunction.Bt709),
                TransferFunctionKind.Pq => Describe(TransferFunction.Pq, 10000),
                TransferFunctionKind.Hlg when parameters.HlgPeakNits is { } peak && parameters.HlgSystemGamma is { } gamma
                    => Describe(gamut == new RgbGamut(RgbPrimaries.Bt2020, WhitePoint.D65)
                        ? TransferFunction.Hlg(peak, gamma)
                        : TransferFunction.HlgForRgbGamut(peak, gamma), peak),
                TransferFunctionKind.Gamma => Describe(TransferFunction.Gamma(transfer.FixedGamma ??
                    parameters.TransferParameters.GetValueOrDefault("gamma", transfer.Parameters["gamma"].Default))),
                TransferFunctionKind.Bt709Scene => Describe(TransferFunction.Bt709Scene),
                TransferFunctionKind.HlgScene => Describe(TransferFunction.HlgScene),
                TransferFunctionKind.SonySLog3 => Describe(TransferFunction.SonySLog3),
                TransferFunctionKind.FujifilmFLog2 => Describe(TransferFunction.FujifilmFLog2),
                TransferFunctionKind.AppleLog => Describe(TransferFunction.AppleLog),
                TransferFunctionKind.NikonNLog => Describe(TransferFunction.NikonNLog),
                TransferFunctionKind.PanasonicVLog => Describe(TransferFunction.PanasonicVLog),
                TransferFunctionKind.CanonLog3 => Describe(TransferFunction.CanonLog3),
                _ => null,
            };

            ColorSpace? Describe(TransferFunction curve, double? fixedUnit = null)
            {
                if (description.Semantics.Luminance == RgbLuminanceState.RelativeWhite)
                {
                    return fixedUnit is null ? ColorSpace.Rgb(gamut, curve, LuminanceDefinition.RelativeWhite) : null;
                }

                var unit = fixedUnit ?? transfer.LinearUnitNits ?? transfer.Unit switch
                {
                    ColorLinearUnit.RelativeWhite => parameters.SdrWhiteNits,
                    ColorLinearUnit.AbsoluteNits => 1,
                    ColorLinearUnit.SceneRelative => parameters.SceneUnitNits ?? transfer.SceneUnitNits,
                    _ => null,
                };
                return unit is { } linearUnit
                    ? ColorSpace.Rgb(gamut, curve, LuminanceDefinition.Absolute(description.Pixels.ReferenceWhite, linearUnit))
                    : null;
            }
        }

        private static Chromaticity Xy(TransformChromaticity value) => new(value.X, value.Y);
    }
}

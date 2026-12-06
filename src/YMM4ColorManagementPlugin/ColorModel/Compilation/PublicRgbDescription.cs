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

        internal static ColorSpace? TryDescribe(RgbColorDescription description)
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
            if (transfer.SampledTransfer is { } sampled)
            {
                return Describe(sampled, transfer.SampleUnitNits);
            }

            var preset = transfer.Source.Id;
            if (!presets.Documents.TryGetValue(preset, out var embedded) || embedded.Digest != transfer.Source.Digest)
            {
                return transfer.Decode == "x" && transfer.Encode == "x"
                    ? Describe(TransferFunction.Linear) : null;
            }

            return preset switch
            {
                "linear" => Describe(TransferFunction.Linear),
                "srgb" => Describe(TransferFunction.Srgb),
                "bt709" or "bt709-scene" => Describe(TransferFunction.Bt709),
                "pq" => Describe(TransferFunction.Pq, 10000),
                "hlg" when parameters.HlgPeakNits is { } peak && parameters.HlgSystemGamma is { } gamma &&
                    gamut == new RgbGamut(RgbPrimaries.Bt2020, WhitePoint.D65)
                    => Describe(TransferFunction.Hlg(peak, gamma), peak),
                "gamma-2.2" => Describe(TransferFunction.Gamma(2.2)),
                "gamma-2.4" => Describe(TransferFunction.Gamma(2.4)),
                "gamma" => Describe(TransferFunction.Gamma(parameters.TransferParameters.GetValueOrDefault("gamma",
                    transfer.Parameters["gamma"].Default))),
                _ => null,
            };

            ColorSpace? Describe(TransferFunction curve, double? fixedUnit = null)
            {
                if (description.Semantics.Luminance == RgbLuminanceState.RelativeWhite)
                {
                    return fixedUnit is null ? ColorSpace.Rgb(gamut, curve, LuminanceDefinition.RelativeWhite) : null;
                }

                var unit = fixedUnit ?? transfer.Unit switch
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

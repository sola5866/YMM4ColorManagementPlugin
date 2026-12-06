using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    // 生成ソースが渡した値を、既存の入力配置で照合できる色定義にする。
    internal static class PublicSourceColor
    {
        private static readonly ColorDefinitionCatalog catalog = SharedColorPresetCatalog.GetBuiltIn();
        private static readonly ColorDefinitionView view = new(catalog);
        private static readonly IReadOnlyDictionary<RgbGamut, string> namedGamuts = catalog.Documents.Values
            .Where(document => document.Kind == "rgb-primaries")
            .Select(document => (Id: document.Id, Rgb: ((RgbPrimariesDefinition)TypedColorDefinition.Read(document)).Primaries))
            .GroupBy(entry => new RgbGamut(RgbPrimaries.FromXy(Point(entry.Rgb.Red), Point(entry.Rgb.Green), Point(entry.Rgb.Blue)),
                new WhitePoint(Point(entry.Rgb.White))))
            .ToDictionary(group => group.Key, group => group.First().Id);

        internal static SourceRgbDescription Describe(ColorSpace space, AlphaMode alpha)
        {
            ArgumentNullException.ThrowIfNull(space);
            var white = space.Luminance.ReferenceWhiteNits ?? 1;
            var unit = space.Luminance.LinearUnitNits ?? 1;
            var curve = space.Transfer;
            bool hdr = curve.Kind is TransferFunctionKind.Pq or TransferFunctionKind.Hlg;
            var id = curve.Kind switch
            {
                TransferFunctionKind.Linear => "linear",
                TransferFunctionKind.Srgb => "srgb",
                TransferFunctionKind.Bt709 => "bt709",
                TransferFunctionKind.Gamma when curve.DecodingExponent == 2.2 => "gamma-2.2",
                TransferFunctionKind.Gamma when curve.DecodingExponent == 2.4 => "gamma-2.4",
                TransferFunctionKind.Gamma => "gamma",
                TransferFunctionKind.Pq => "pq",
                TransferFunctionKind.Hlg => "hlg",
                TransferFunctionKind.Sampled => "linear",
                _ => throw new NotSupportedException("This source transfer is not available for item placement."),
            };

            var transferParameters = id == "gamma"
                ? new Dictionary<string, double> { ["gamma"] = curve.DecodingExponent!.Value } : null;
            var parameters = new EncodingParameters(white, transferParameters, sceneUnitNits: null,
                hlgPeakNits: curve.NominalPeakNits, hlgSystemGamma: curve.SystemGamma);
            var peak = curve.NominalPeakNits ?? Math.Max(white, unit);
            var relative = space.Luminance.ReferenceWhiteNits is null;
            var luminance = relative ? RgbLuminanceState.RelativeWhite : RgbLuminanceState.Absolute;
            var reference = curve.Kind == TransferFunctionKind.Hlg ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred;
            var hasIndependentUnit = !hdr && white != unit;
            var gamutId = namedGamuts.GetValueOrDefault(space.Gamut);
            if (gamutId is not null && !hasIndependentUnit && curve.Kind != TransferFunctionKind.Sampled)
            {
                var root = SharedColorPresetCatalog.ResolveEncoding(gamutId, id);
                return Prepare(root, view, []);
            }

            var documents = new List<ColorDefinitionDocument>();
            ColorDefinitionDocument? customGamut = null;
            if (gamutId is null)
            {
                customGamut = ColorDefinitionDocument.Read(JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    kind = "rgb-primaries",
                    id = "source-primaries",
                    displayName = "Source RGB primaries",
                    red = Coordinates(space.Primaries.Red),
                    green = Coordinates(space.Primaries.Green),
                    blue = Coordinates(space.Primaries.Blue),
                    white = Coordinates(space.WhitePoint.Value)
                }));
                documents.Add(customGamut);
            }

            var transfer = catalog.GetDocument(id);
            ColorDefinitionDocument? customTransfer = null;
            if (curve.Kind == TransferFunctionKind.Sampled)
            {
                var fields = JsonSerializer.Deserialize<Dictionary<string, object>>(transfer.CanonicalJson)!;
                fields["id"] = "source-sampled-transfer";
                fields["domain"] = new { minimum = curve.DecodeSamples[0].Encoded, maximum = curve.DecodeSamples[^1].Encoded };
                fields["decodeSamples"] = curve.DecodeSamples.Select(point => new { encoded = point.Encoded, linear = point.Linear });
                if (hasIndependentUnit)
                {
                    fields["linearUnit"] = "absolute-nits";
                    fields["sampleUnitNits"] = unit;
                }
                customTransfer = ColorDefinitionDocument.Read(JsonSerializer.Serialize(fields));
                documents.Add(customTransfer);
            }
            else if (hasIndependentUnit)
            {
                // 画素の基準白と線形値 1 の輝度を別々に再現する。
                var fields = JsonSerializer.Deserialize<Dictionary<string, object>>(transfer.CanonicalJson)!;
                fields["id"] = "source-transfer";
                fields["linearUnit"] = "absolute-nits";
                var scale = unit.ToString("G17", CultureInfo.InvariantCulture);
                fields["decode"] = "(" + fields["decode"] + ") * " + scale;
                fields["encode"] = Regex.Replace(fields["encode"].ToString()!, @"\bx\b", "(x / " + scale + ")");
                customTransfer = ColorDefinitionDocument.Read(JsonSerializer.Serialize(fields));
                documents.Add(customTransfer);
            }

            var combined = ColorDefinitionDocument.Read(JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                kind = "encoding",
                id = "source-rgb",
                displayName = "Source RGB",
                primaries = customGamut is not null ? Ref(customGamut, "item") : Ref(catalog.GetDocument(gamutId!), "catalog"),
                transfer = customTransfer is not null ? Ref(customTransfer, "item") : Ref(transfer, "catalog")
            }));
            documents.Add(combined);
            return Prepare(combined.Reference(DefinitionScope.Item),
                new ColorDefinitionView(catalog, new(DefinitionScope.Item, documents)),
                documents.Select(document => new DefinitionSource(document.Reference(DefinitionScope.Item), document.CanonicalJson)));

            SourceRgbDescription Prepare(EncodingReference encoding, ColorDefinitionView definitions, IEnumerable<DefinitionSource> owned)
            {
                var plan = ResolvedRgbEncodingPlan.Create(definitions, encoding, parameters, white, peak);
                var actual = plan.DescribeResolved(reference, luminance, alpha);
                return new SourceRgbDescription(new ColorEncoding(encoding, parameters), actual.Pixels, actual.Semantics, owned);
            }
        }

        private static object Ref(ColorDefinitionDocument document, string scope)
            => new { scope, id = document.Id, digest = document.Digest };

        private static object Coordinates(Chromaticity point) => new { x = point.X, y = point.Y };

        private static Chromaticity Point(TransformChromaticity point) => new(point.X, point.Y);
    }
}

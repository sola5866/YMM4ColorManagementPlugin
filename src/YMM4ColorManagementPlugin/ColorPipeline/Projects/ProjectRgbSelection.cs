using System.IO;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    internal sealed record ProjectRgbSelection(string GamutId, string TransferId, ProjectRgbParameters? Parameters = null)
    {
        internal string EncodingId => TransferId.Length == 0 ? GamutId : GamutId + "-" + TransferId;

        internal static ProjectRgbSelection FromEncodingId(string id)
        {
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            if (catalog.TryGetDocument(id, out var document)
                && TypedColorDefinition.Read(document) is EncodingDefinition encoding)
            {
                return new(encoding.Primaries.Id, encoding.Transfer.Id);
            }

            return new(id, string.Empty);
        }

        internal ProjectTimelineColorSpace CreateColorSpace(double whiteNits)
        {
            var reference = SharedColorPresetCatalog.ResolveEncoding(GamutId, TransferId);
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            var encoding = (EncodingDefinition)TypedColorDefinition.Read(catalog.Resolve(reference));
            var transfer = (TransferDefinition)TypedColorDefinition.Read(catalog.Resolve(encoding.Transfer));
            var vector = encoding.Vector is { } vectorReference
                ? (HlgVectorDefinition)TypedColorDefinition.Read(catalog.Resolve(vectorReference)) : null;
            if (transfer.Unit == ColorLinearUnit.SceneRelative && vector is null)
            {
                throw new InvalidDataException("project-color-transfer-input-only:" + TransferId);
            }

            var peak = vector is not null ? Parameters?.HlgPeakNits ?? vector.PeakNits
                : transfer.Unit == ColorLinearUnit.AbsoluteNits ? 10000 : whiteNits;
            return new()
            {
                Selection = this,
                Definition = JsonSerializer.SerializeToElement(new { scope = "catalog", id = reference.Id }),
                ReferenceKind = transfer.Unit == ColorLinearUnit.SceneRelative ? "scene-referred" : "display-referred",
                ReferenceWhiteNits = whiteNits,
                NominalPeakNits = peak,
                TransferParameters = Parameters?.Transfer,
                HlgPeakNits = vector is null ? Parameters?.HlgPeakNits : peak,
                HlgSystemGamma = Parameters?.HlgSystemGamma ?? vector?.SystemGamma,
            };
        }

        internal static bool SameValues(ProjectRgbSelection left, ProjectRgbSelection right)
        {
            var a = left.Parameters?.Transfer;
            var b = right.Parameters?.Transfer;
            return left.GamutId == right.GamutId && left.TransferId == right.TransferId
                && left.Parameters?.HlgPeakNits == right.Parameters?.HlgPeakNits
                && left.Parameters?.HlgSystemGamma == right.Parameters?.HlgSystemGamma
                && (a?.Count ?? 0) == (b?.Count ?? 0)
                && (a is null || a.All(setting => b is not null
                    && b.TryGetValue(setting.Key, out var value) && value.Equals(setting.Value)));
        }

        internal ProjectRgbSelection Copy() => this with
        {
            Parameters = Parameters is null ? null : Parameters with
            {
                Transfer = Parameters.Transfer is null ? null : new(Parameters.Transfer, StringComparer.Ordinal)
            }
        };
    }

    internal sealed record ProjectRgbParameters(Dictionary<string, double>? Transfer = null,
        double? HlgPeakNits = null, double? HlgSystemGamma = null);
}

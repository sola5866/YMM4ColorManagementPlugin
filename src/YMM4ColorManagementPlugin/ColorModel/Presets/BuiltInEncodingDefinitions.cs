using System.Collections.Concurrent;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.ColorModel.Presets
{
    internal sealed class BuiltInEncodingDefinitions
    {
        internal const string HlgOotfOperation = "hlg-ootf";
        private const double HlgDefaultPeakNits = 1000;
        private const double HlgDefaultSystemGamma = 1.2;

        private readonly IReadOnlyDictionary<string, ColorDefinitionDocument> documents;
        private readonly string[] gamutIds;
        private readonly ConcurrentDictionary<string, ColorDefinitionDocument> combinations = new(StringComparer.Ordinal);

        internal BuiltInEncodingDefinitions(IReadOnlyDictionary<string, ColorDefinitionDocument> documents)
        {
            this.documents = documents;
            gamutIds = documents.Values.Where(value => value.Kind == "rgb-primaries").Select(value => value.Id).ToArray();
        }

        internal ColorDefinitionDocument Resolve(string gamutId, string transferId)
        {
            Require(gamutId, "rgb-primaries");
            Require(transferId, "transfer");
            var id = gamutId + "-" + transferId;
            return combinations.GetOrAdd(id, _ => Create(gamutId, transferId, id));
        }

        internal ColorDefinitionDocument? FindById(string id)
        {
            if (combinations.TryGetValue(id, out var cached))
            {
                return cached;
            }

            if (FindAxes(id) is not { } axes)
            {
                return null;
            }

            var transfer = (TransferDefinition)TypedColorDefinition.Read(documents[axes.Transfer]);
            return transfer.RequiredVectorOperation is { } operation && !documents.ContainsKey(operation + "-" + axes.Gamut)
                ? null : Resolve(axes.Gamut, axes.Transfer);
        }

        internal static ColorDefinitionDocument CreateHlgVector(ColorDefinitionDocument gamut)
        {
            // 既存の参照が同じ定義を解決できるよう、ID と定義名を維持する。
            var vector = ColorDefinitionDocument.Read(JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                kind = "vector-transform",
                id = HlgOotfOperation + "-" + gamut.Id,
                displayName = "HLG OOTF " + gamut.Id,
                mathSemanticsVersion = 1,
                operation = HlgOotfOperation,
                primaries = Reference(gamut),
                peakNits = HlgDefaultPeakNits,
                systemGamma = HlgDefaultSystemGamma
            }));

            _ = TypedColorDefinition.Read(vector);
            return vector;
        }

        private (string Gamut, string Transfer)? FindAxes(string id)
        {
            // 色域と伝達関数の ID にもハイフンが入り得る。定義の型で区切り位置を確かめる。
            string? gamut = null;
            string? transfer = null;
            foreach (var candidate in gamutIds)
            {
                if (id.Length <= candidate.Length + 1 || id[candidate.Length] != '-'
                    || !id.StartsWith(candidate, StringComparison.Ordinal))
                {
                    continue;
                }

                var suffix = id[(candidate.Length + 1)..];
                if (!documents.TryGetValue(suffix, out var definition) || definition.Kind != "transfer")
                {
                    continue;
                }

                if (gamut is not null)
                {
                    throw new InvalidDataException("color-preset-encoding-id-ambiguous:" + id);
                }

                gamut = candidate;
                transfer = suffix;
            }

            return gamut is null ? null : (gamut, transfer!);
        }

        private ColorDefinitionDocument Create(string gamutId, string transferId, string id)
        {
            if (FindAxes(id) != (gamutId, transferId))
            {
                throw new InvalidDataException("color-preset-encoding-id-ambiguous:" + id);
            }

            var gamut = documents[gamutId];
            var transfer = documents[transferId];
            if (documents.ContainsKey(id))
            {
                throw new InvalidDataException("color-preset-encoding-id-duplicate:" + id);
            }

            var definition = (TransferDefinition)TypedColorDefinition.Read(transfer);
            ColorDefinitionDocument? vector = null;
            if (definition.RequiredVectorOperation is not null)
            {
                vector = Require(definition.RequiredVectorOperation + "-" + gamutId, "vector-transform");
                if (TypedColorDefinition.Read(vector) is not HlgVectorDefinition hlg
                    || hlg.Primaries != gamut.Reference(DefinitionScope.Catalog)
                    || definition.Unit != ColorLinearUnit.SceneRelative)
                {
                    throw new InvalidDataException("color-preset-vector-primaries-mismatch:" + id);
                }
            }

            var fields = new Dictionary<string, object>
            {
                ["schemaVersion"] = 1,
                ["kind"] = "encoding",
                ["id"] = id,
                ["displayName"] = EncodingDisplayName(gamut, transfer.Id),
                ["primaries"] = Reference(gamut),
                ["transfer"] = Reference(transfer)
            };
            if (vector is not null)
            {
                fields.Add("vector", Reference(vector));
            }

            return ColorDefinitionDocument.Read(JsonSerializer.Serialize(fields));
        }

        // 画面表示から独立した定義名。生成した参照は従来の同じ色のダイジェストを保つ。
        private static string EncodingDisplayName(ColorDefinitionDocument gamut, string transferId)
        {
            if (transferId == "gamma-2.4" && gamut.Id is "bt470bg-d65" or "smpte170m-d65")
            {
                return gamut.DisplayName + " / gamma 2.4";
            }

            var name = transferId.EndsWith("-scene", StringComparison.Ordinal) ? gamut.Id : gamut.Id switch
            {
                "bt470bg-d65" => "BT.601 (625)",
                "smpte170m-d65" => "BT.601 (525)",
                "p3-d65" => "P3 D65",
                _ => gamut.Id
            };
            return name + " / " + transferId;
        }

        private ColorDefinitionDocument Require(string id, string kind)
            => documents.TryGetValue(id, out var document) && document.Kind == kind
                ? document : throw new InvalidDataException("color-preset-" + kind + "-unknown:" + id);

        private static object Reference(ColorDefinitionDocument document)
            => new { scope = "catalog", id = document.Id, digest = document.Digest };
    }
}

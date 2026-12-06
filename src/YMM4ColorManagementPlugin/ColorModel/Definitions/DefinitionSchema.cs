using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Text.Json;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Definitions
{
    internal static class DefinitionSchema
    {
        /// <summary>共通ヘッダーが検証済みの定義を、種類ごとの規則で検証して型付きの値にします。</summary>
        internal static TypedColorDefinition Read(ColorDefinitionDocument source)
        {
            using var json = JsonDocument.Parse(source.CanonicalJson);
            var root = json.RootElement;
            return source.Kind switch
            {
                "rgb-primaries" => PrimariesDefinitionReader.Read(source, root),
                "transfer" => TransferDefinitionReader.Read(source, root),
                "encoding" => ReadEncoding(source, root),
                "vector-transform" => ReadVector(source, root),
                "curve-table" => CurveTableDefinitionReader.Read(source, root),
                _ => throw Error("kind-unsupported")
            };
        }
        internal static void RootFields(JsonElement root, params string[] names)
            => Fields(root, ["schemaVersion", "kind", "id", "displayName", .. names]);
        internal static void Fields(JsonElement value, params string[] names)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                throw Error("object-required");
            }

            foreach (var field in value.EnumerateObject())
            {
                if (!names.Contains(field.Name, StringComparer.Ordinal))
                {
                    throw Error("field-unknown:" + field.Name);
                }
            }
        }
        internal static JsonElement Required(JsonElement value, string field)
            => value.TryGetProperty(field, out var result) ? result : throw Error("field-missing:" + field);
        internal static string Text(JsonElement value, string field) => ColorDefinitionDocument.RequiredText(value, field);
        internal static double Number(JsonElement value, string field)
        {
            var element = Required(value, field);
            if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var number) || !double.IsFinite(number))
            {
                throw Error("number-invalid:" + field);
            }

            return number;
        }
        internal static bool Boolean(JsonElement value, string field)
        {
            var element = Required(value, field);
            if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Error("boolean-invalid:" + field);
            }

            return element.GetBoolean();
        }
        internal static ScalarDomain Domain(JsonElement parent)
        {
            var domain = Required(parent, "domain");
            Fields(domain, "minimum", "maximum");
            var min = Number(domain, "minimum");
            var max = Number(domain, "maximum");
            if (min >= max)
            {
                throw Error("domain-invalid");
            }

            return new(min, max);
        }
        internal static EncodingReference Reference(JsonElement value)
        {
            Fields(value, "scope", "id", "digest");
            var scope = Text(value, "scope") switch
            {
                "catalog" => DefinitionScope.Catalog,
                "project" => DefinitionScope.Project,
                "item" => DefinitionScope.Item,
                _ => throw Error("scope-unsupported")
            };
            return new(scope, Text(value, "id"), Text(value, "digest"));
        }
        private static TypedColorDefinition ReadEncoding(ColorDefinitionDocument source, JsonElement root)
        {
            RootFields(root, "primaries", "transfer", "vector");
            return new EncodingDefinition(source, Reference(Required(root, "primaries")), Reference(Required(root, "transfer")),
                root.TryGetProperty("vector", out var vector) ? Reference(vector) : null);
        }
        private static HlgVectorDefinition ReadVector(ColorDefinitionDocument source, JsonElement root)
        {
            RootFields(root, "operation", "mathSemanticsVersion", "primaries", "peakNits", "systemGamma");
            Version(root, "mathSemanticsVersion");
            if (Text(root, "operation") != "hlg-ootf")
            {
                throw Error("vector-operation-unsupported");
            }

            var peak = Number(root, "peakNits");
            var gamma = Number(root, "systemGamma");
            if (peak <= 0 || gamma <= 0 || !float.IsFinite((float)peak) || !float.IsFinite((float)gamma)
                || (float)peak == 0 || (float)gamma == 0)
            {
                throw Error("hlg-parameters-invalid");
            }

            return new(source, Reference(Required(root, "primaries")), peak, gamma);
        }
        internal static void Version(JsonElement value, string field)
        {
            var element = Required(value, field);
            if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var version) || version != 1)
            {
                throw Error("version-unsupported:" + field);
            }
        }
        internal static InvalidDataException Error(string reason) => new("color-definition-" + reason);
    }
}

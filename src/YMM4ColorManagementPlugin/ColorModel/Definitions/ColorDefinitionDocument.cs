using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Definitions
{
    /// <summary>
    /// サイズ上限内で正規化した色定義です。共通ヘッダーと参照形式を検証します。
    /// 定義の種類に応じた検証は <see cref="TypedColorDefinition.Read"/> で行います。
    /// </summary>
    internal sealed class ColorDefinitionDocument
    {
        private string? digest;
        private TypedColorDefinition? parsedDefinition;

        private ColorDefinitionDocument(string id, string kind, string name, string json,
            IReadOnlyList<EncodingReference> dependencies)
        {
            Id = id;
            Kind = kind;
            DisplayName = name;
            CanonicalJson = json;
            Dependencies = dependencies;
        }
        public string Id
        {
            get;
        }
        public string Kind
        {
            get;
        }
        public string DisplayName
        {
            get;
        }
        public string CanonicalJson
        {
            get;
        }
        public string Digest => Volatile.Read(ref digest) ?? LazyInitializer.EnsureInitialized(ref digest,
            () => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson))));
        public IReadOnlyList<EncodingReference> Dependencies
        {
            get;
        }
        internal TypedColorDefinition ReadTyped() => Volatile.Read(ref parsedDefinition) ??
            LazyInitializer.EnsureInitialized(ref parsedDefinition, () => DefinitionSchema.Read(this));
        /// <summary>この定義を配置するスコープと、現在の内容のダイジェストを組み合わせます。</summary>
        public EncodingReference Reference(DefinitionScope scope) => new(scope, Id, Digest);

        public static ColorDefinitionDocument Read(string json) => Read(json, out _);

        // カタログの構築時は、伝達関数全体を型に変換せずにベクトル演算の要否を確認する。
        internal static ColorDefinitionDocument Read(string json, out bool requiresVector)
        {
            ArgumentNullException.ThrowIfNull(json);
            if (Encoding.UTF8.GetByteCount(json) > 1024 * 1024)
            {
                throw new InvalidDataException("color-definition-document-limit");
            }

            using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            var root = parsed.RootElement;
            using var bytes = new MemoryStream();
            using (var writer = new Utf8JsonWriter(bytes))
            {
                CanonicalDefinitionJson.Write(root, writer);
            }

            if (bytes.Length > 1024 * 1024)
            {
                throw new InvalidDataException("color-definition-document-limit");
            }

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var schema)
                || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1)
            {
                throw new InvalidDataException("color-definition-schema-unsupported");
            }

            var id = RequiredText(root, "id");
            EncodingReference.ValidateId(id);
            var kind = RequiredText(root, "kind");
            if (kind is not ("rgb-primaries" or "transfer" or "encoding" or "vector-transform" or "curve-table"))
            {
                throw new InvalidDataException("color-definition-kind-unsupported");
            }

            requiresVector = kind == "transfer" && root.TryGetProperty("requiredVectorOperation", out _);
            var name = RequiredText(root, "displayName");
            var references = new List<EncodingReference>();
            CollectReferences(root, references);
            return new(id, kind, name, Encoding.UTF8.GetString(bytes.ToArray()),
                new ReadOnlyCollection<EncodingReference>(references));
        }

        internal static string RequiredText(JsonElement value, string name)
        {
            if (!value.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.String
                || field.GetString() is not { Length: > 0 and <= 65536 } text)
            {
                throw new InvalidDataException("color-definition-field-invalid:" + name);
            }

            return text;
        }
        private static void CollectReferences(JsonElement value, List<EncodingReference> references)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                if (value.TryGetProperty("scope", out _))
                {
                    if (value.EnumerateObject().Count() != 3)
                    {
                        throw new InvalidDataException("color-definition-reference-fields");
                    }

                    var scope = RequiredText(value, "scope") switch
                    {
                        "catalog" => DefinitionScope.Catalog,
                        "project" => DefinitionScope.Project,
                        "item" => DefinitionScope.Item,
                        _ => throw new InvalidDataException("color-definition-scope-unsupported")
                    };
                    references.Add(new(scope, RequiredText(value, "id"), RequiredText(value, "digest")));
                    return;
                }
                foreach (var property in value.EnumerateObject())
                {
                    CollectReferences(property.Value, references);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in value.EnumerateArray())
                {
                    CollectReferences(element, references);
                }
            }
        }
    }
}

using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Text;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Catalog
{
    /// <summary>保存されたスコープと ID を、読込み時点の定義とダイジェストへ解決します。</summary>
    internal static class PresetReferenceJson
    {
        internal static EncodingReference ReadReference(JsonElement value, ColorDefinitionCatalog presets,
            Func<DefinitionScope, string, EncodingReference>? resolveOwned = null)
        {
            var (scope, id) = ReadId(value);
            return ResolveReference(scope, id, presets, resolveOwned);
        }

        // 保存形式で参照先を識別する項目は、スコープと ID の二つ。
        internal static (DefinitionScope Scope, string Id) ReadId(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                throw Bad("reference-fields");
            }

            var names = value.EnumerateObject().Select(field => field.Name).ToArray();
            if (names.Length != names.Distinct(StringComparer.Ordinal).Count())
            {
                throw Bad("reference-fields");
            }

            return ReadIdFields(value);
        }

        private static (DefinitionScope Scope, string Id) ReadIdFields(JsonElement value)
        {
            if (!value.TryGetProperty("scope", out _) || !value.TryGetProperty("id", out _))
            {
                throw Bad("reference-fields");
            }

            var scope = Text(value, "scope") switch
            {
                "catalog" => DefinitionScope.Catalog,
                "project" => DefinitionScope.Project,
                "item" => DefinitionScope.Item,
                _ => throw Bad("scope-unsupported")
            };
            var id = Text(value, "id");
            if (id.Length is < 1 or > 128 || !char.IsAsciiLetterOrDigit(id[0])
                || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            {
                throw Bad("id-invalid");
            }

            return (scope, id);
        }

        private static EncodingReference ResolveReference(DefinitionScope scope, string id,
            ColorDefinitionCatalog presets, Func<DefinitionScope, string, EncodingReference>? resolveOwned)
        {
            if (scope == DefinitionScope.Catalog)
            {
                return ById(presets, id);
            }

            return resolveOwned?.Invoke(scope, id) ?? throw Bad("scope-unavailable");
        }

        internal static EncodingReference ById(ColorDefinitionCatalog catalog, string id)
            => catalog.TryGetDocument(id, out var definition) ? definition.Reference(catalog.Scope)
                : throw Bad("id-unknown:" + id);

        internal static void WriteReference(Utf8JsonWriter writer, EncodingReference reference)
        {
            writer.WriteStartObject();
            writer.WriteString("scope", reference.Scope switch
            {
                DefinitionScope.Catalog => "catalog",
                DefinitionScope.Project => "project",
                DefinitionScope.Item => "item",
                _ => throw Bad("scope-unsupported")
            });
            writer.WriteString("id", reference.Id);
            writer.WriteEndObject();
        }

        internal static void WriteDefinition(Utf8JsonWriter writer, ColorDefinitionDocument definition)
        {
            using var json = JsonDocument.Parse(definition.CanonicalJson);
            Rewrite(json.RootElement, writer, null);
        }

        internal static void WriteDefinition(Utf8JsonWriter writer, JsonElement definition)
            => Rewrite(definition, writer, null);

        // 参照先から先に復元する。プリセットの内容が変わると、参照元のダイジェストも変わる。
        internal static ColorDefinitionCatalog ReadCatalog(JsonElement values, DefinitionScope scope,
            ColorDefinitionCatalog presets, ColorDefinitionCatalog? project = null)
        {
            if (values.ValueKind != JsonValueKind.Array)
            {
                throw Bad("definitions-kind");
            }

            var sources = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var value in values.EnumerateArray())
            {
                if (Encoding.UTF8.GetByteCount(value.GetRawText()) > 1024 * 1024)
                {
                    throw Bad("document-limit");
                }

                if (!sources.TryAdd(Text(value, "id"), value))
                {
                    throw Bad("id-duplicate");
                }
            }
            var result = new Dictionary<string, ColorDefinitionDocument>(StringComparer.Ordinal);
            var active = new HashSet<string>(StringComparer.Ordinal);
            var heights = new Dictionary<string, int>(StringComparer.Ordinal);
            long bytes = 0;
            ColorDefinitionDocument Visit(string id, int depth)
            {
                if (depth > 64)
                {
                    throw Bad("dependency-depth");
                }

                if (result.TryGetValue(id, out var known))
                {
                    if (depth + heights[id] > 64)
                    {
                        throw Bad("dependency-depth");
                    }

                    return known;
                }
                if (!sources.TryGetValue(id, out var source))
                {
                    throw Bad("id-unknown:" + id);
                }

                if (!active.Add(id))
                {
                    throw Bad("reference-cycle");
                }

                var height = 0;
                EncodingReference ResolveOwned(DefinitionScope targetScope, string targetId)
                {
                    if (targetScope == scope)
                    {
                        var target = Visit(targetId, depth + 1);
                        height = Math.Max(height, heights[targetId] + 1);
                        return target.Reference(scope);
                    }
                    if (targetScope == DefinitionScope.Project && project is not null)
                    {
                        return ById(project, targetId);
                    }

                    throw Bad("scope-unavailable");
                }
                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream))
                {
                    Rewrite(source, writer, (targetScope, targetId) => ResolveReference(targetScope, targetId, presets, ResolveOwned));
                }

                var document = ColorDefinitionDocument.Read(Encoding.UTF8.GetString(stream.ToArray()));
                _ = TypedColorDefinition.Read(document);
                bytes += Encoding.UTF8.GetByteCount(document.CanonicalJson);
                if (bytes > 16 * 1024 * 1024)
                {
                    throw Bad("snapshot-limit");
                }

                active.Remove(id);
                heights.Add(id, height);
                result.Add(id, document);
                return document;
            }
            foreach (var id in sources.Keys.Order(StringComparer.Ordinal))
            {
                Visit(id, 0);
            }

            return new(scope, result.Values);
        }

        private static void Rewrite(JsonElement value, Utf8JsonWriter writer,
            Func<DefinitionScope, string, EncodingReference>? resolve)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var fields = value.EnumerateObject().ToArray();
                if (fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length)
                {
                    throw Bad("duplicate-property");
                }
                // 読込みは現在のダイジェストを補い、保存はダイジェストを取り除く。
                if (value.TryGetProperty("scope", out _))
                {
                    var (scope, id) = ReadIdFields(value);
                    if (resolve is not null)
                    {
                        var reference = resolve(scope, id);
                        writer.WriteStartObject();
                        writer.WriteString("scope", Text(value, "scope"));
                        writer.WriteString("id", reference.Id);
                        writer.WriteString("digest", reference.Digest);
                        writer.WriteEndObject();
                    }
                    else
                    {
                        writer.WriteStartObject();
                        foreach (var field in fields)
                        {
                            if (field.Name != "digest")
                            {
                                field.WriteTo(writer);
                            }
                        }

                        writer.WriteEndObject();
                    }
                    return;
                }
                writer.WriteStartObject();
                foreach (var field in fields)
                {
                    writer.WritePropertyName(field.Name);
                    Rewrite(field.Value, writer, resolve);
                }
                writer.WriteEndObject();
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                writer.WriteStartArray();
                foreach (var element in value.EnumerateArray())
                {
                    Rewrite(element, writer, resolve);
                }

                writer.WriteEndArray();
            }
            else
            {
                value.WriteTo(writer);
            }
        }

        private static string Text(JsonElement value, string name)
            => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field)
                && field.ValueKind == JsonValueKind.String && field.GetString() is { Length: > 0 } text
                ? text : throw Bad("field-invalid:" + name);
        private static InvalidDataException Bad(string reason) => new("preset-reference-json-" + reason);
    }
}

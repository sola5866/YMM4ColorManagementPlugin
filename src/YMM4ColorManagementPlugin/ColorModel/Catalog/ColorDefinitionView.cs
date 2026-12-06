using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Catalog
{
    /// <summary>処理中に使うカタログを固定し、参照が指定したスコープから定義を解決します。</summary>
    internal sealed class ColorDefinitionView : IColorDefinitionView
    {
        private readonly IReadOnlyDictionary<DefinitionScope, ColorDefinitionCatalog> scopes;
        public ColorDefinitionView(params ColorDefinitionCatalog[] catalogs)
        {
            ArgumentNullException.ThrowIfNull(catalogs);
            var values = new Dictionary<DefinitionScope, ColorDefinitionCatalog>();
            long size = 0;
            foreach (var catalog in catalogs)
            {
                ArgumentNullException.ThrowIfNull(catalog);
                if (!values.TryAdd(catalog.Scope, catalog))
                {
                    throw new InvalidDataException("color-definition-scope-duplicate");
                }

                size += catalog.CanonicalJsonUtf8Bytes;
                if (size > ColorDefinitionCatalog.MaximumSnapshotUtf8Bytes)
                {
                    throw new InvalidDataException("color-definition-snapshot-limit");
                }
            }
            scopes = values;
        }
        public ColorDefinitionDocument Resolve(EncodingReference reference)
        {
            ArgumentNullException.ThrowIfNull(reference);
            if (!scopes.TryGetValue(reference.Scope, out var catalog))
            {
                throw new InvalidDataException("color-definition-scope-unavailable");
            }

            return catalog.ResolveInScope(reference);
        }
        DefinitionSource IColorDefinitionView.Resolve(EncodingReference reference)
        {
            var document = Resolve(reference);
            return new(document.Reference(reference.Scope), document.CanonicalJson);
        }
        /// <summary>参照をたどり、各定義がそれを参照する定義より先に並ぶ一覧を返します。</summary>
        public IReadOnlyList<ColorDefinitionDocument> ResolveDependencies(EncodingReference root) =>
            ResolveDependencies(root, static (_, document) => document).AsReadOnly();

        internal List<(EncodingReference Reference, ColorDefinitionDocument Document)> ResolveDependencyEntries(EncodingReference root) =>
            ResolveDependencies(root, static (reference, document) => (reference, document));

        private List<T> ResolveDependencies<T>(EncodingReference root, Func<EncodingReference, ColorDefinitionDocument, T> select)
        {
            var active = new HashSet<EncodingReference>();
            var heights = new Dictionary<EncodingReference, int>();
            var dependencies = new List<T>();
            int Visit(EncodingReference reference, int depth)
            {
                if (depth > 64)
                {
                    throw new InvalidDataException("color-definition-dependency-depth");
                }

                if (heights.TryGetValue(reference, out var knownHeight))
                {
                    // 同じ定義に別の経路から到達したときも、その先を含む深さを検証する。
                    if (depth + knownHeight > 64)
                    {
                        throw new InvalidDataException("color-definition-dependency-depth");
                    }

                    return knownHeight;
                }
                if (!active.Add(reference))
                {
                    throw new InvalidDataException("color-definition-reference-cycle");
                }

                var document = Resolve(reference);
                // 広いスコープの定義は、より狭いスコープの定義に依存できない。
                if (document.Dependencies.Any(d => d.Scope > reference.Scope))
                {
                    throw new InvalidDataException("color-definition-scope-reverse-dependency");
                }

                var height = 0;
                foreach (var dependency in document.Dependencies)
                {
                    height = Math.Max(height, 1 + Visit(dependency, depth + 1));
                }

                active.Remove(reference);
                heights.Add(reference, height);
                dependencies.Add(select(reference, document));
                return height;
            }
            Visit(root, 0);
            return dependencies;
        }
    }
}

using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>借用したビューから、指定した定義とその参照先だけを取り出し、不変ビューに保持します。</summary>
    internal static class BorrowedColorDefinitionSnapshot
    {
        internal static ColorDefinitionView Capture(IColorDefinitionView view, EncodingReference root)
        {
            ArgumentNullException.ThrowIfNull(view);
            ArgumentNullException.ThrowIfNull(root);
            var documents = new Dictionary<(DefinitionScope Scope, string Id), ColorDefinitionDocument>();
            var active = new HashSet<EncodingReference>();
            long size = 0;
            void Visit(EncodingReference reference, int depth)
            {
                if (depth > 64)
                {
                    throw new InvalidDataException("color-definition-dependency-depth");
                }

                if (active.Contains(reference))
                {
                    throw new InvalidDataException("color-definition-reference-cycle");
                }

                if (documents.TryGetValue((reference.Scope, reference.Id), out var known))
                {
                    if (known.Digest != reference.Digest)
                    {
                        throw new InvalidDataException("color-definition-digest-mismatch:" + reference.Id);
                    }

                    return;
                }
                var document = view is ColorDefinitionView owned ? owned.Resolve(reference) : ReadBorrowed(reference);
                size += System.Text.Encoding.UTF8.GetByteCount(document.CanonicalJson);
                if (size > 16 * 1024 * 1024)
                {
                    throw new InvalidDataException("color-definition-snapshot-limit");
                }

                if (document.Dependencies.Any(dependency => dependency.Scope > reference.Scope))
                {
                    throw new InvalidDataException("color-definition-scope-reverse-dependency");
                }

                documents.Add((reference.Scope, reference.Id), document);
                active.Add(reference);
                foreach (var dependency in document.Dependencies)
                {
                    Visit(dependency, depth + 1);
                }

                active.Remove(reference);
            }
            Visit(root, 0);
            var frozen = new ColorDefinitionView(Enum.GetValues<DefinitionScope>()
                .Select(scope => new ColorDefinitionCatalog(scope, documents.Where(entry => entry.Key.Scope == scope).Select(entry => entry.Value))).ToArray());
            // 共通の参照先へ別経路から到達する場合も、その先を含めて深さの上限を再検証する。
            _ = frozen.ResolveDependencies(root);
            return frozen;

            ColorDefinitionDocument ReadBorrowed(EncodingReference reference)
            {
                // 独立した提供元から受け取る JSON は、内容を確認してから不変の定義として採用する。
                var source = view.Resolve(reference);
                if (source is null || source.Reference != reference)
                {
                    throw new InvalidDataException("color-definition-source-reference-mismatch");
                }

                var document = ColorDefinitionDocument.Read(source.Json);
                if (document.Reference(reference.Scope) != reference)
                {
                    throw new InvalidDataException("color-definition-source-digest-mismatch");
                }

                return document;
            }
        }
    }
}

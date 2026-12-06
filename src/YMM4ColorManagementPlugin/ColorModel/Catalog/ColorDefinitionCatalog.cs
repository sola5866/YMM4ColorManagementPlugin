using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Collections.ObjectModel;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Catalog
{
    /// <summary>一つのスコープに属する色定義を、ID ごとに保持する不変カタログです。</summary>
    internal sealed class ColorDefinitionCatalog
    {
        internal const int MaximumSnapshotUtf8Bytes = 16 * 1024 * 1024;

        private readonly Func<string, ColorDefinitionDocument?>? findEncoding;

        public ColorDefinitionCatalog(DefinitionScope scope, IEnumerable<ColorDefinitionDocument> documents)
            : this(scope, documents, null)
        {
        }

        internal ColorDefinitionCatalog(DefinitionScope scope, IEnumerable<ColorDefinitionDocument> documents,
            Func<string, ColorDefinitionDocument?>? findEncoding)
        {
            this.findEncoding = findEncoding;
            if (!Enum.IsDefined(scope))
            {
                throw new ArgumentOutOfRangeException(nameof(scope));
            }

            ArgumentNullException.ThrowIfNull(documents);
            var values = new Dictionary<string, ColorDefinitionDocument>(StringComparer.Ordinal);
            var size = 0;
            foreach (var document in documents)
            {
                ArgumentNullException.ThrowIfNull(document);
                size = checked(size + System.Text.Encoding.UTF8.GetByteCount(document.CanonicalJson));
                if (size > MaximumSnapshotUtf8Bytes)
                {
                    throw new InvalidDataException("color-definition-snapshot-limit");
                }

                if (!values.TryAdd(document.Id, document))
                {
                    throw new InvalidDataException("color-definition-id-duplicate:" + document.Id);
                }
            }
            Scope = scope;
            Documents = new ReadOnlyDictionary<string, ColorDefinitionDocument>(values);
            CanonicalJsonUtf8Bytes = size;
        }
        public DefinitionScope Scope
        {
            get;
        }
        public IReadOnlyDictionary<string, ColorDefinitionDocument> Documents
        {
            get;
        }
        internal int CanonicalJsonUtf8Bytes
        {
            get;
        }
        /// <summary>スコープ、ID、ダイジェストがすべて一致する定義を返します。</summary>
        /// <exception cref="InvalidDataException">参照先が存在しないか、内容が参照時点と異なる場合に発生します。</exception>
        public ColorDefinitionDocument Resolve(EncodingReference reference)
        {
            ArgumentNullException.ThrowIfNull(reference);
            if (reference.Scope != Scope)
            {
                throw new InvalidDataException("color-definition-scope-mismatch");
            }

            return ResolveInScope(reference);
        }

        /// <summary>指定した ID の定義を取得します。組み込みの RGB 色は必要になった時点で解決します。</summary>
        public ColorDefinitionDocument GetDocument(string id)
            => TryGetDocument(id, out var document) ? document
                : throw new KeyNotFoundException("color-definition-id-unknown:" + id);

        public bool TryGetDocument(string id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ColorDefinitionDocument? document)
        {
            return Documents.TryGetValue(id, out document) || (document = findEncoding?.Invoke(id)) is not null;
        }

        internal ColorDefinitionDocument ResolveInScope(EncodingReference reference)
        {
            if (!TryGetDocument(reference.Id, out var document))
            {
                throw new InvalidDataException("color-definition-id-unknown:" + reference.Id);
            }

            if (document.Digest != reference.Digest)
            {
                throw new InvalidDataException("color-definition-digest-mismatch:" + reference.Id);
            }

            return document;
        }
    }
}

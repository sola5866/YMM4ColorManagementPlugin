using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.ColorModel.Presets
{
    /// <summary>埋め込みの v1 色定義と、それらから生成する定義を初回に検証し、不変カタログを返します。</summary>
    internal static class SharedColorPresetCatalog
    {
        private const string ResourcePrefix = "YMM4ColorManagementPlugin.ColorModel.Presets.v1.";
        private static readonly Lazy<(ColorDefinitionCatalog Catalog, BuiltInEncodingDefinitions Encodings)> BuiltIn = new(LoadEmbedded);
        public static ColorDefinitionCatalog GetBuiltIn() => BuiltIn.Value.Catalog;

        /// <summary>インストール済みの色域と伝達関数から RGB の色定義参照を取得します。</summary>
        public static EncodingReference ResolveEncoding(string gamutId, string transferId)
            => BuiltIn.Value.Encodings.Resolve(gamutId, transferId).Reference(DefinitionScope.Catalog);

        internal static bool SupportsHlg(string gamutId)
            => GetBuiltIn().Documents.ContainsKey(BuiltInEncodingDefinitions.HlgOotfOperation + "-" + gamutId);

        private static (ColorDefinitionCatalog Catalog, BuiltInEncodingDefinitions Encodings) LoadEmbedded()
        {
            var assembly = typeof(SharedColorPresetCatalog).Assembly;
            var resources = assembly.GetManifestResourceNames()
                .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                    && name.EndsWith(".json", StringComparison.Ordinal)).Order(StringComparer.Ordinal);
            return Load(resources.Select(ReadResource));

            string ReadResource(string resource)
            {
                using var stream = assembly.GetManifestResourceStream(resource)
                    ?? throw new InvalidDataException("color-preset-resource-unavailable");
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
        }

        internal static (ColorDefinitionCatalog Catalog, BuiltInEncodingDefinitions Encodings) Load(IEnumerable<string> sources)
        {
            var documents = new List<ColorDefinitionDocument>();
            bool requiresHlgVector = false;
            foreach (var json in sources)
            {
                var document = ColorDefinitionDocument.Read(json);
                var typed = TypedColorDefinition.Read(document);
                // 既定値で復号式を解析し、符号化式があれば同じ値で解析する。
                if (typed is TransferDefinition transfer)
                {
                    requiresHlgVector |= transfer.RequiredVectorOperation == BuiltInEncodingDefinitions.HlgOotfOperation;
                    var parameters = transfer.Parameters.ToDictionary(pair => pair.Key, pair => pair.Value.Default, StringComparer.Ordinal);
                    _ = ScalarExpression.Parse(transfer.Decode, parameters);
                    if (transfer.Encode is { } encode)
                    {
                        _ = ScalarExpression.Parse(encode, parameters);
                    }
                }
                if (typed is CurveTableDefinition)
                {
                    throw new InvalidDataException("color-preset-item-table-forbidden");
                }

                documents.Add(document);
            }

            if (documents.Count == 0)
            {
                throw new InvalidDataException("color-preset-empty");
            }

            // OOTF が使える色域だけにベクトルを登録する。撮影色域の原色行列はそのまま使える。
            if (requiresHlgVector)
            {
                var vectors = documents.Where(document => document.Kind == "rgb-primaries"
                    && ScalarEncodingPreparation.SupportsHlg((RgbPrimariesDefinition)TypedColorDefinition.Read(document)))
                    .Select(BuiltInEncodingDefinitions.CreateHlgVector).ToArray();
                documents.AddRange(vectors);
            }

            var encodings = new BuiltInEncodingDefinitions(documents.ToDictionary(document => document.Id, StringComparer.Ordinal));
            var catalog = new ColorDefinitionCatalog(DefinitionScope.Catalog, documents, encodings.FindById);
            var view = new ColorDefinitionView(catalog);
            // 単独の JSON の検証を終えた後、一覧全体で依存先の不足や循環を確認する。
            foreach (var document in documents)
            {
                _ = view.ResolveDependencies(document.Reference(DefinitionScope.Catalog));
            }

            return (catalog, encodings);
        }
    }
}

using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.ColorModel.Presets
{
    /// <summary>ビルド時に検証した v1 色定義から、不変カタログを構築します。</summary>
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

        // 固定ガンマには編集項目を設けない。旧設定に保存された同じ指数は引き続き受け付ける。
        internal static double? ResolveParameters(TransferDefinition transfer, IReadOnlyDictionary<string, double>? parameters)
        {
            var gamma = transfer.FixedGamma ?? transfer.Parameters.GetValueOrDefault("gamma")?.Default;
            if (parameters is not null)
            {
                foreach (var (name, value) in parameters)
                {
                    if (name != "gamma" || gamma is null)
                    {
                        throw ColorEncodingCompiler.Error("parameter-unknown:" + name);
                    }

                    if (transfer.FixedGamma is { } fixedGamma ? value != fixedGamma :
                        value < transfer.Parameters[name].Minimum || value > transfer.Parameters[name].Maximum)
                    {
                        throw ColorEncodingCompiler.Error("parameter-range:" + name);
                    }

                    gamma = value;
                }
            }

            if (gamma is { } exponent)
            {
                ScalarEncodingPreparation.PositiveFloat(exponent);
                ScalarEncodingPreparation.PositiveFloat(1 / exponent);
            }

            return gamma;
        }

        private static (ColorDefinitionCatalog Catalog, BuiltInEncodingDefinitions Encodings) LoadEmbedded()
        {
            var assembly = typeof(SharedColorPresetCatalog).Assembly;
            var resources = assembly.GetManifestResourceNames()
                .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                    && name.EndsWith(".json", StringComparison.Ordinal)).Order(StringComparer.Ordinal);
            return CreateCatalog(resources.Select(ReadResource));

            string ReadResource(string resource)
            {
                using var stream = assembly.GetManifestResourceStream(resource)
                    ?? throw new InvalidDataException("color-preset-resource-unavailable");
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
        }

        // シェーダー生成時に、実行時には使われない定義も含めて検証する。
        internal static void ValidateBuiltIn() => Validate(GetBuiltIn());

        internal static (ColorDefinitionCatalog Catalog, BuiltInEncodingDefinitions Encodings) Load(IEnumerable<string> sources)
        {
            var result = CreateCatalog(sources);
            Validate(result.Catalog);
            return result;
        }

        private static (ColorDefinitionCatalog Catalog, BuiltInEncodingDefinitions Encodings) CreateCatalog(IEnumerable<string> sources)
        {
            var documents = new List<ColorDefinitionDocument>();
            bool requiresHlgVector = false;
            foreach (var json in sources)
            {
                var document = ColorDefinitionDocument.Read(json, out var requiresVector);
                requiresHlgVector |= requiresVector;
                if (document.Kind == "curve-table")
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
            return (catalog, encodings);
        }

        private static void Validate(ColorDefinitionCatalog catalog)
        {
            var view = new ColorDefinitionView(catalog);
            foreach (var document in catalog.Documents.Values)
            {
                if (TypedColorDefinition.Read(document) is TransferDefinition transfer)
                {
                    _ = ResolveParameters(transfer, null);
                }
                _ = view.ResolveDependencies(document.Reference(DefinitionScope.Catalog));
            }
        }
    }
}

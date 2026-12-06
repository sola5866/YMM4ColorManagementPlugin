using System.IO;
using System.Collections.ObjectModel;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;

namespace YMM4ColorManagementPlugin.ColorModel.Presets
{
    internal sealed record ColorGamutPreset(
        string Id,
        string DisplayName,
        Chromaticity Red,
        Chromaticity Green,
        Chromaticity Blue,
        Chromaticity White);

    internal enum TransferCurveKind
    {
        Linear,
        Bt709,
        Srgb,
        Gamma,
        Pq,
        Hlg,
    }

    internal sealed record TransferParameterDefinition(
        string Id,
        string DisplayName,
        double Default,
        double Minimum,
        double Maximum,
        double Step);

    internal sealed record TransferPreset
    {
        public TransferPreset(string id, string displayName, TransferCurveKind curve, IReadOnlyList<TransferParameterDefinition> parameters)
        {
            Id = id;
            DisplayName = displayName;
            Curve = curve;
            Parameters = Array.AsReadOnly(parameters.ToArray());
        }

        public string Id
        {
            get;
        }
        public string DisplayName
        {
            get;
        }
        public TransferCurveKind Curve
        {
            get;
        }
        public IReadOnlyList<TransferParameterDefinition> Parameters
        {
            get;
        }
    }

    /// <summary>UI 用の色域と伝達関数のプリセットを読み込み、大文字・小文字を区別せずに ID を解決します。</summary>
    internal sealed class ColorPresetCatalog
    {
        public const int SupportedSchemaVersion = 1;

        private readonly IReadOnlyDictionary<string, ColorGamutPreset> gamuts;
        private readonly IReadOnlyDictionary<string, TransferPreset> transfers;

        private ColorPresetCatalog(
            Dictionary<string, ColorGamutPreset> gamuts,
            Dictionary<string, TransferPreset> transfers)
        {
            this.gamuts = new ReadOnlyDictionary<string, ColorGamutPreset>(new Dictionary<string, ColorGamutPreset>(gamuts, StringComparer.OrdinalIgnoreCase));
            this.transfers = new ReadOnlyDictionary<string, TransferPreset>(new Dictionary<string, TransferPreset>(transfers, StringComparer.OrdinalIgnoreCase));
        }

        public IReadOnlyDictionary<string, ColorGamutPreset> Gamuts => gamuts;
        public IReadOnlyDictionary<string, TransferPreset> Transfers => transfers;

        public ColorGamutPreset GetGamut(string id) =>
            TryGetGamut(id, out var preset)
                ? preset
                : throw new KeyNotFoundException($"Unknown color gamut preset '{id}'.");

        public bool TryGetGamut(string id, out ColorGamutPreset preset) =>
            gamuts.TryGetValue(id, out preset!)
            || TryGetVideoSourceGamut(id, out preset!);

        public TransferPreset GetTransfer(string id) =>
            transfers.TryGetValue(id, out var preset)
                ? preset
                : string.Equals(id, "smpte170m", StringComparison.OrdinalIgnoreCase)
                    ? Smpte170MDisplayTransfer
                : throw new KeyNotFoundException($"Unknown transfer preset '{id}'.");

        // CST が動画の色を再解釈するときに使う。UI に列挙するプリセット一覧には加えない。
        private static readonly TransferPreset Smpte170MDisplayTransfer = new(
            "smpte170m", "SMPTE 170M (SDR display)", TransferCurveKind.Gamma,
            [new("gamma", "Gamma", 2.4, 2.4, 2.4, 0.01)]);

        private static bool TryGetVideoSourceGamut(string id, out ColorGamutPreset preset)
        {
            if (string.Equals(id, "smpte170m-d65", StringComparison.OrdinalIgnoreCase))
            {
                preset = new("smpte170m-d65", "SMPTE 170M (D65)",
                    new(0.630, 0.340), new(0.310, 0.595), new(0.155, 0.070), new(0.3127, 0.3290));
                return true;
            }
            if (string.Equals(id, "bt470bg-d65", StringComparison.OrdinalIgnoreCase))
            {
                preset = new("bt470bg-d65", "BT.470 BG (D65)",
                    new(0.640, 0.330), new(0.290, 0.600), new(0.150, 0.060), new(0.3127, 0.3290));
                return true;
            }
            preset = null!;
            return false;
        }

        /// <summary>指定したディレクトリの v1 から色域と伝達関数を読み、両方そろったカタログを返します。</summary>
        public static ColorPresetCatalog Load(string presetRoot)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(presetRoot);
            var versionRoot = Path.Combine(presetRoot, "v1");
            var gamuts = LoadGamuts(Path.Combine(versionRoot, "gamuts"));
            var transfers = LoadTransfers(Path.Combine(versionRoot, "transfers"));
            if (gamuts.Count == 0)
            {
                throw new InvalidDataException("The color preset catalog contains no gamut presets.");
            }

            if (transfers.Count == 0)
            {
                throw new InvalidDataException("The color preset catalog contains no transfer presets.");
            }

            return new ColorPresetCatalog(gamuts, transfers);
        }

        /// <summary>埋め込みの UI 用プリセットから不変の一覧を作ります。選択中の値は利用側が管理します。</summary>
        public static ColorPresetCatalog LoadEmbedded()
        {
            const string prefix = "YMM4ColorManagementPlugin.ColorModel.Presets.Ui.v1.";
            var assembly = typeof(ColorPresetCatalog).Assembly;
            var gamuts = new Dictionary<string, ColorGamutPreset>(StringComparer.OrdinalIgnoreCase);
            var transfers = new Dictionary<string, TransferPreset>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            {
                using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException("color-ui-preset-resource-missing");
                using var reader = new StreamReader(stream);
                var json = reader.ReadToEnd();
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                if (name.StartsWith(prefix + "gamuts.", StringComparison.Ordinal))
                {
                    var document = JsonSerializer.Deserialize<GamutDocument>(json, options) ?? throw new InvalidDataException("color-ui-preset-empty");
                    ValidateHeader(document.SchemaVersion, document.Kind, "gamut", document.Id, name);
                    var preset = new ColorGamutPreset(document.Id!, RequiredText(document.DisplayName, "displayName", name),
                        ValidateChromaticity(document.Red, "red", name), ValidateChromaticity(document.Green, "green", name),
                        ValidateChromaticity(document.Blue, "blue", name), ValidateChromaticity(document.White, "white", name));
                    if (!gamuts.TryAdd(preset.Id, preset))
                    {
                        throw new InvalidDataException("color-ui-gamut-duplicate");
                    }

                    _ = ColorGamutTransform.CreateRgbToXyz(preset);
                }
                else if (name.StartsWith(prefix + "transfers.", StringComparison.Ordinal))
                {
                    var document = JsonSerializer.Deserialize<TransferDocument>(json, options) ?? throw new InvalidDataException("color-ui-preset-empty");
                    ValidateHeader(document.SchemaVersion, document.Kind, "transfer", document.Id, name);
                    if (!Enum.TryParse<TransferCurveKind>(document.Curve, true, out var curve))
                    {
                        throw new InvalidDataException("color-ui-curve-unsupported");
                    }

                    var parameters = (document.Parameters ?? []).Select(parameter => ValidateParameter(parameter, name)).ToArray();
                    if (parameters.Select(parameter => parameter.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != parameters.Length ||
                        (curve == TransferCurveKind.Gamma ? parameters.Length != 1 || !parameters[0].Id.Equals("gamma", StringComparison.OrdinalIgnoreCase) : parameters.Length != 0))
                    {
                        throw new InvalidDataException("color-ui-parameter-shape");
                    }

                    var preset = new TransferPreset(document.Id!, RequiredText(document.DisplayName, "displayName", name), curve, parameters);
                    if (!transfers.TryAdd(preset.Id, preset))
                    {
                        throw new InvalidDataException("color-ui-transfer-duplicate");
                    }
                }
                else
                {
                    throw new InvalidDataException("color-ui-resource-kind");
                }
            }
            if (gamuts.Count == 0 || transfers.Count == 0)
            {
                throw new InvalidDataException("color-ui-catalog-empty");
            }

            return new ColorPresetCatalog(gamuts, transfers);
        }

        private static Dictionary<string, ColorGamutPreset> LoadGamuts(string folder)
        {
            EnsureFolder(folder);
            var result = new Dictionary<string, ColorGamutPreset>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.OrdinalIgnoreCase))
            {
                var document = Deserialize<GamutDocument>(path);
                ValidateHeader(document.SchemaVersion, document.Kind, "gamut", document.Id, path);
                var preset = new ColorGamutPreset(
                    document.Id!, RequiredText(document.DisplayName, "displayName", path),
                    ValidateChromaticity(document.Red, "red", path),
                    ValidateChromaticity(document.Green, "green", path),
                    ValidateChromaticity(document.Blue, "blue", path),
                    ValidateChromaticity(document.White, "white", path));
                if (!result.TryAdd(preset.Id, preset))
                {
                    throw new InvalidDataException($"Duplicate gamut preset id '{preset.Id}' in '{path}'.");
                }

                _ = ColorGamutTransform.CreateRgbToXyz(preset);
            }
            return result;
        }

        private static Dictionary<string, TransferPreset> LoadTransfers(string folder)
        {
            EnsureFolder(folder);
            var result = new Dictionary<string, TransferPreset>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.OrdinalIgnoreCase))
            {
                var document = Deserialize<TransferDocument>(path);
                ValidateHeader(document.SchemaVersion, document.Kind, "transfer", document.Id, path);
                if (!Enum.TryParse<TransferCurveKind>(document.Curve, true, out var curve))
                {
                    throw new InvalidDataException($"Unsupported transfer curve '{document.Curve}' in '{path}'.");
                }

                var parameters = (document.Parameters ?? [])
                    .Select(parameter => ValidateParameter(parameter, path))
                    .ToArray();
                if (parameters.Select(parameter => parameter.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != parameters.Length)
                {
                    throw new InvalidDataException($"Duplicate transfer parameter id in '{path}'.");
                }

                if (curve == TransferCurveKind.Gamma && (parameters.Length != 1 || !parameters[0].Id.Equals("gamma", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidDataException($"Gamma transfer '{path}' must declare exactly one 'gamma' parameter.");
                }

                if (curve != TransferCurveKind.Gamma && parameters.Length != 0)
                {
                    throw new InvalidDataException($"Transfer curve '{curve}' does not accept parameters in '{path}'.");
                }

                var preset = new TransferPreset(
                    document.Id!, RequiredText(document.DisplayName, "displayName", path), curve, parameters);
                if (!result.TryAdd(preset.Id, preset))
                {
                    throw new InvalidDataException($"Duplicate transfer preset id '{preset.Id}' in '{path}'.");
                }
            }
            return result;
        }

        private static T Deserialize<T>(string path)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path), new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                }) ?? throw new InvalidDataException($"Preset '{path}' is empty.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Preset '{path}' is not valid JSON: {ex.Message}", ex);
            }
        }

        private static void ValidateHeader(int schemaVersion, string? kind, string expectedKind, string? id, string path)
        {
            if (schemaVersion != SupportedSchemaVersion)
            {
                throw new InvalidDataException($"Unsupported schemaVersion '{schemaVersion}' in '{path}'.");
            }

            if (!string.Equals(kind, expectedKind, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Expected kind '{expectedKind}' in '{path}'.");
            }

            ValidateId(id, path);
        }

        private static void ValidateId(string? id, string path)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            {
                throw new InvalidDataException($"Invalid preset id '{id}' in '{path}'.");
            }
        }

        private static string RequiredText(string? value, string propertyName, string path) =>
            !string.IsNullOrWhiteSpace(value) && value.Length <= 128
                ? value.Trim()
                : throw new InvalidDataException($"Invalid {propertyName} in '{path}'.");

        private static Chromaticity ValidateChromaticity(ChromaticityDocument? value, string name, string path)
        {
            if (value is null || !double.IsFinite(value.X) || !double.IsFinite(value.Y)
                || value.X <= 0 || value.Y <= 0 || value.X >= 1 || value.Y >= 1 || value.X + value.Y > 1.000001)
            {
                throw new InvalidDataException($"Invalid {name} chromaticity in '{path}'.");
            }

            return new Chromaticity(value.X, value.Y);
        }

        private static TransferParameterDefinition ValidateParameter(TransferParameterDocument value, string path)
        {
            ValidateId(value.Id, path);
            if (!double.IsFinite(value.Default) || !double.IsFinite(value.Minimum)
                || !double.IsFinite(value.Maximum) || !double.IsFinite(value.Step)
                || value.Minimum <= 0 || value.Maximum < value.Minimum || value.Default < value.Minimum
                || value.Default > value.Maximum || value.Step <= 0)
            {
                throw new InvalidDataException($"Invalid transfer parameter '{value.Id}' in '{path}'.");
            }

            return new TransferParameterDefinition(
                value.Id!, RequiredText(value.DisplayName, "parameter displayName", path),
                value.Default, value.Minimum, value.Maximum, value.Step);
        }

        private static void EnsureFolder(string folder)
        {
            if (!Directory.Exists(folder))
            {
                throw new DirectoryNotFoundException($"Color preset folder was not found: '{folder}'.");
            }
        }

        private sealed class GamutDocument
        {
            public int SchemaVersion
            {
                get; set;
            }
            public string? Kind
            {
                get; set;
            }
            public string? Id
            {
                get; set;
            }
            public string? DisplayName
            {
                get; set;
            }
            public ChromaticityDocument? Red
            {
                get; set;
            }
            public ChromaticityDocument? Green
            {
                get; set;
            }
            public ChromaticityDocument? Blue
            {
                get; set;
            }
            public ChromaticityDocument? White
            {
                get; set;
            }
        }

        private sealed class ChromaticityDocument
        {
            public double X
            {
                get; set;
            }
            public double Y
            {
                get; set;
            }
        }

        private sealed class TransferDocument
        {
            public int SchemaVersion
            {
                get; set;
            }
            public string? Kind
            {
                get; set;
            }
            public string? Id
            {
                get; set;
            }
            public string? DisplayName
            {
                get; set;
            }
            public string? Curve
            {
                get; set;
            }
            public TransferParameterDocument[]? Parameters
            {
                get; set;
            }
        }

        private sealed class TransferParameterDocument
        {
            public string? Id
            {
                get; set;
            }
            public string? DisplayName
            {
                get; set;
            }
            public double Default
            {
                get; set;
            }
            public double Minimum
            {
                get; set;
            }
            public double Maximum
            {
                get; set;
            }
            public double Step
            {
                get; set;
            }
        }
    }

}

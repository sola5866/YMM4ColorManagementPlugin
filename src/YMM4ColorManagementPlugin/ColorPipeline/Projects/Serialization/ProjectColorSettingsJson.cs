using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects.Serialization
{
    internal static class ProjectColorSettingsJson
    {
        private const int SchemaVersion = 1;
        private const int MaximumBytes = 1024 * 1024;
        private static readonly JsonSerializerOptions options = new()
        {
            MaxDepth = 32,
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        internal static ProjectColorSettings Read(string json, ProjectColorSettings defaults, ProjectColorDefinitionSnapshot definitions)
        {
            CheckSize(json);
            using var header = JsonDocument.Parse(json, new() { MaxDepth = options.MaxDepth });
            if (header.RootElement.ValueKind != JsonValueKind.Object
                || !header.RootElement.TryGetProperty(nameof(Document.SchemaVersion), out var version)
                || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != SchemaVersion)
            {
                throw Bad("unsupported-version");
            }

            var document = JsonSerializer.Deserialize<Document>(json, options);
            if (document?.Scenes is null)
            {
                throw Bad("document-shape");
            }

            var settings = ProjectColorSettingsNormalizer.Clone(defaults, includeScenes: false);
            // 旧形式では基準設定が保存されていないため、個別設定のないシーンは既定値を使う。
            document.DefaultScene?.ToValue().ApplyTo(settings);
            foreach (var (key, scene) in document.Scenes)
            {
                if (!Guid.TryParseExact(key, "D", out var id) || id == Guid.Empty || scene is null
                    || !settings.Scenes.TryAdd(id, scene.ToValue()))
                {
                    throw Bad("scene-row");
                }
            }

            settings.Timeline.Generation = 1;
            settings.OutputIntentGeneration = 1;
            settings.ValidateColorSpaces(definitions);
            return settings;
        }

        internal static string Write(ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions)
        {
            settings.ValidateColorSpaces(definitions);
            var document = new Document
            {
                SchemaVersion = SchemaVersion,
                DefaultScene = SceneDocument.FromValue(ProjectSceneColorSettings.Capture(settings)),
                Scenes = settings.Scenes.OrderBy(pair => pair.Key).ToDictionary(
                    pair => pair.Key.ToString("D"), pair => SceneDocument.FromValue(pair.Value), StringComparer.Ordinal)
            };
            var json = JsonSerializer.Serialize(document, options);
            CheckSize(json);
            return json;
        }

        internal static string WriteNewProjectSeed(ProjectSceneColorSettings value)
            => JsonSerializer.Serialize(SceneDocument.FromValue(value), options);

        internal static ProjectSceneColorSettings ReadNewProjectSeed(string json, ProjectColorDefinitionSnapshot definitions)
        {
            CheckSize(json);
            var value = (JsonSerializer.Deserialize<SceneDocument>(json, options) ?? throw Bad("new-project-seed")).ToValue();
            var settings = new ProjectColorSettings();
            value.ApplyTo(settings);
            settings.ValidateColorSpaces(definitions);
            return value;
        }

        private static void CheckSize(string json)
        {
            if (Encoding.UTF8.GetByteCount(json) > MaximumBytes)
            {
                throw Bad("byte-limit");
            }
        }

        private static InvalidDataException Bad(string reason) => new("project-color-settings-" + reason);

        private sealed class Document
        {
            public required int SchemaVersion { get; init; }
            public SceneDocument? DefaultScene
            {
                get;
                init;
            }
            public Dictionary<string, SceneDocument>? Scenes
            {
                get;
                init;
            } = [];
        }

        private sealed class SceneDocument
        {
            public required ColorDocument Output { get; init; }
            public required ModeDocument Timeline { get; init; }
            public required ModeDocument Background { get; init; }
            public required double SdrPlacementWhiteNits { get; init; }
            public required double HdrTargetPeakNits { get; init; }

            internal ProjectSceneColorSettings ToValue() => new(
                (Output ?? throw Bad("scene-output")).ToValue(),
                ReadMode(Timeline, "FollowOutput"),
                ReadMode(Background, ProjectBackgroundColorSettings.FollowTimeline),
                SdrPlacementWhiteNits, HdrTargetPeakNits);

            internal static SceneDocument FromValue(ProjectSceneColorSettings value) => new()
            {
                Output = ColorDocument.FromValue(value.Output),
                Timeline = WriteMode(value.TimelineColor, "FollowOutput"),
                Background = WriteMode(value.Background, ProjectBackgroundColorSettings.FollowTimeline),
                SdrPlacementWhiteNits = value.SdrPlacementWhiteNits,
                HdrTargetPeakNits = value.HdrTargetPeakNits,
            };

            private static ProjectRgbSelection? ReadMode(ModeDocument? document, string followMode)
                => document switch
                {
                    { Mode: "Explicit", Color: { } color } => color.ToValue(),
                    { Mode: var mode, Color: null } when mode == followMode => null,
                    _ => throw Bad("scene-color-mode")
                };

            private static ModeDocument WriteMode(ProjectRgbSelection? color, string followMode)
                => color is null ? new(followMode, null) : new("Explicit", ColorDocument.FromValue(color));
        }

        private sealed record ModeDocument([property: JsonRequired] string Mode, ColorDocument? Color);

        private sealed record ColorDocument([property: JsonRequired] string GamutId, [property: JsonRequired] string TransferId,
            ProjectRgbParameters? Parameters)
        {
            internal ProjectRgbSelection ToValue()
            {
                if (string.IsNullOrWhiteSpace(GamutId) || string.IsNullOrWhiteSpace(TransferId))
                {
                    throw Bad("color-id");
                }

                return new(GamutId, TransferId, Parameters);
            }

            internal static ColorDocument FromValue(ProjectRgbSelection value)
                => new(value.GamutId, value.TransferId, value.Parameters);
        }
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    internal sealed class ProjectColorSettings
    {
        internal ProjectTimelineColorSettings Timeline { get; set; } = new() { ColorSpaceMode = ProjectTimelineColorSettings.FollowProjectOutput };
        internal ProjectTimelineColorSpace ResolveTimelineColorSpace(ProjectColorDefinitionSnapshot definitions)
        {
            var value = SelectTimelineColorSpace();
            _ = value.Resolve(definitions);
            return value;
        }
        // 選択時には現在の値を取り出す。色変換を再コンパイルする必要はない。
        // 操作の準備段階で、選んだ定義を再利用できるか検証する。
        internal ProjectTimelineColorSpace SelectTimelineColorSpace()
        {
            Timeline.Validate();
            if (Timeline.FollowsOutput)
            {
                return Output.Color.CreateColorSpace(Timeline.SdrPlacementWhiteNits);
            }

            if (Timeline.ExplicitColorSpace.Selection is { } selection)
            {
                return selection.CreateColorSpace(Timeline.SdrPlacementWhiteNits);
            }

            var profile = Timeline.ColorSpace;
            if (profile != "custom")
            {
                return ProjectTimelineColorSettings.CreateColor(profile, Timeline.SdrPlacementWhiteNits);
            }
            return Timeline.ExplicitColorSpace.Clone();
        }
        // プロジェクトの受け付け、編集、保存時は、現在選ばれていない手動設定も検証する。
        // フレーム処理では検証済みの有効なタイムラインカラースペースだけを使う。
        internal string? SettingsReadError { get; set; }
        internal double OutputWhiteNits => DefaultSdrWhiteNits;
        internal double OutputHdrPeakNits => DefaultHdrPeakNits;

        internal Dictionary<Guid, ProjectSceneColorSettings> Scenes { get; set; } = [];

        internal ProjectSceneColorSettings SceneValue(Guid id)
            => Scenes.TryGetValue(id, out var scene) ? scene : ProjectSceneColorSettings.Capture(this);

        internal ProjectColorSettings ForScene(Guid id)
        {
            if (!Scenes.TryGetValue(id, out var scene))
            {
                return this;
            }

            var settings = ProjectColorSettingsNormalizer.Clone(this, includeScenes: false);
            scene.ApplyTo(settings);
            return settings;
        }

        internal static bool SameScenes(ProjectColorSettings left, ProjectColorSettings right)
            => left.Scenes.Count == right.Scenes.Count && left.Scenes.All(pair =>
                right.Scenes.TryGetValue(pair.Key, out var value) && ProjectSceneColorSettings.SameValues(pair.Value, value));

        internal void ValidateColorSpaces(ProjectColorDefinitionSnapshot definitions)
        {
            Timeline.Validate();
            Background.Validate();
            Output.Validate();
            _ = Timeline.ExplicitColorSpace.Resolve(definitions);
            _ = ResolveTimelineColorSpace(definitions);
            _ = Output.Color.CreateColorSpace(DefaultSdrWhiteNits).Resolve(definitions);
            if (Background.ColorSpaceMode == ProjectBackgroundColorSettings.Explicit)
            {
                _ = Background.Resolve(this, definitions, new());
            }

            foreach (var id in Scenes.Keys)
            {
                var settings = ForScene(id);
                settings.ValidateColorSpaces(definitions);
            }
        }
        public string ParticipationMode { get; set; } = "managed";
        public string FallbackInputProfile { get; set; } = "sdr-bt709";
        internal ProjectBackgroundColorSettings Background { get; set; } = new() { ColorSpaceMode = ProjectBackgroundColorSettings.FollowTimeline };
        internal ProjectOutputColorSettings Output { get; set; } = new();

        // 納品用のプロファイル ID は SDK と Writer の受け渡しに使う。
        internal string DefaultOutputProfile
        {
            get => Output.ProfileId; set => Output.ProfileId = value;
        }
        internal string BackgroundProfile
        {
            get => Background.ProfileSelector; set => Background.ProfileSelector = value;
        }
        public double DefaultSdrWhiteNits
        {
            get => Timeline.SdrPlacementWhiteNits; set => Timeline.SdrPlacementWhiteNits = value;
        }
        public double DefaultHdrPeakNits
        {
            get => Timeline.ToneMappingPeakNits; set => Timeline.ToneMappingPeakNits = value;
        }
        [JsonIgnore] public long OutputIntentGeneration { get; set; } = 1;

    }


    internal static class ProjectColorSettingsNormalizer
    {
        public static ProjectColorSettings Clone(ProjectColorSettings source, bool includeScenes = true) => new()
        {
            Timeline = source.Timeline.Clone(validate: false),
            SettingsReadError = source.SettingsReadError,
            ParticipationMode = source.ParticipationMode,
            FallbackInputProfile = source.FallbackInputProfile,
            Output = source.Output with { Color = source.Output.Color.Copy() },
            Background = source.Background with { Color = source.Background.Color.Copy() },
            Scenes = includeScenes ? CloneScenes(source) : [],
            OutputIntentGeneration = source.OutputIntentGeneration,
        };
        internal static Dictionary<Guid, ProjectSceneColorSettings> CloneScenes(ProjectColorSettings source)
            => source.Scenes.ToDictionary(pair => pair.Key, pair => pair.Value.Copy());

        public static ProjectColorSettings Normalize(ProjectColorSettings settings)
        {
            settings.DefaultSdrWhiteNits = NormalizeWhite(settings.DefaultSdrWhiteNits);
            settings.DefaultHdrPeakNits = IsPositiveFinite(settings.DefaultHdrPeakNits) ? Math.Clamp(settings.DefaultHdrPeakNits, 1, 10000) : 1000;
            settings.Timeline.Validate();
            settings.ParticipationMode = settings.ParticipationMode?.Trim().ToLowerInvariant() == "managed"
                ? "managed"
                : "legacy";
            settings.FallbackInputProfile = NormalizeProfile(settings.FallbackInputProfile, "sdr-bt709");
            if (settings.Output.Color.TransferId.Length == 0)
            {
                settings.DefaultOutputProfile = "sdr-bt709";
            }

            settings.OutputIntentGeneration = Math.Max(1, settings.OutputIntentGeneration);
            return settings;
        }

        private static double NormalizeWhite(double value) =>
            IsPositiveFinite(value) ? Math.Clamp(value, 1, 1000) : 100;

        private static string NormalizeProfile(string? value, string fallback) => value?.Trim().ToLowerInvariant() switch
        {
            "sdr-bt709" or "bt709" => "sdr-bt709",
            "sdr-bt2020" or "bt2020-sdr" => "sdr-bt2020",
            "srgb" => "srgb",
            "hdr-bt2100-pq" or "pq" => "hdr-bt2100-pq",
            "hdr-bt2100-hlg" or "hlg" => "hdr-bt2100-hlg",
            _ => fallback,
        };

        private static bool IsPositiveFinite(double value) => value > 0 && double.IsFinite(value);
    }

}

using YMM4ColorManagementPlugin.ColorPipeline.Projects.Serialization;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Text.Json.Serialization;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    internal sealed class ProjectOutputIntent
    {
        internal ProjectBackgroundColorSettings Background { get; set; } = new();
        public string BackgroundProfile
        {
            get => Background.ProfileSelector; set => Background.ProfileSelector = value;
        }
        private string outputProfile = "sdr-bt709";
        public string OutputProfile
        {
            get => outputProfile;
            set
            {
                if (outputProfile != value)
                {
                    OutputColor = null;
                    outputProfile = value;
                }
            }
        }

        internal ProjectRgbSelection? OutputColor { get; set; }
        internal string? SettingsReadError { get; set; }
        public double SdrReferenceWhiteNits { get; set; } = 100;
        public double HdrTargetPeakNits { get; set; } = 1000;
        public long Generation { get; set; } = 1;

        // プロジェクトの出力意図を値として取り出す。エフェクトと RGB の要求では同じ値を使う。
        // プロジェクトの設定はエフェクトの実行に依存しない。
        internal static (ResolvedRgbEncodingPlan Resolved, ManagedEffectProcessingSemantics Semantics) ResolveColor(
            ProjectColorSettings settings, IColorDefinitionView definitions, ColorEncodingPlanCache? cache = null)
        {
            var snapshot = ProjectColorSettingsNormalizer.Normalize(ProjectColorSettingsNormalizer.Clone(settings, includeScenes: false));
            var white = snapshot.OutputWhiteNits;
            var color = snapshot.Output.Color.CreateColorSpace(white);
            var hlg = color.ReferenceKind == "scene-referred";
            var peak = color.NominalPeakNits;
            var parameters = color.Parameters();
            var reference = SharedColorPresetCatalog.ResolveEncoding(snapshot.Output.Color.GamutId, snapshot.Output.Color.TransferId);
            return (cache?.Prepare(definitions, reference, parameters, white, peak, requireInverse: true)
                ?? ResolvedRgbEncodingPlan.Create(definitions, reference, parameters, white, peak, requireInverse: true),
                new(hlg ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred, white, peak));
        }

    }

    // 実行中に使うスナップショット。編集した値の永続化は ProjectColorSettingsJson が担当する。
    internal sealed class ProjectColorPolicyState
    {
        public ProjectTimelineColorSettings? Timeline
        {
            get; set;
        }
        public ProjectOutputIntent Output { get; set; } = new();
        internal ProjectColorPolicyState Clone()
        {
            if (Timeline is null || Output is null || Output.Generation < 1)
            {
                throw new System.IO.InvalidDataException("project-color-policy-state-shape");
            }

            Timeline.Validate();
            _ = ProjectOutputIntentEditing.FreezeValidated(Output);
            return new()
            {
                Timeline = Timeline.Clone(),
                Output = new()
                {
                    Background = Output.Background with
                    {
                    },
                    OutputProfile = Output.OutputProfile,
                    OutputColor = Output.OutputColor?.Copy(),
                    SettingsReadError = Output.SettingsReadError,
                    SdrReferenceWhiteNits = Timeline.SdrPlacementWhiteNits,
                    HdrTargetPeakNits = Timeline.ToneMappingPeakNits,
                    Generation = Output.Generation
                }
            };
        }
        public static ProjectColorPolicyState From(ProjectColorSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            return new()
            {
                Timeline = settings.Timeline.Clone(),
                Output = ProjectOutputIntentEditing.Capture(settings)
            };
        }
        public ProjectColorSettings ApplyTo(ProjectColorSettings pluginSettings)
        {
            var result = ProjectColorSettingsNormalizer.Clone(pluginSettings);
            result.Timeline = Timeline!.Clone();
            if (Output.OutputColor is { } color)
            {
                result.Output.Color = color.Copy();
            }
            else
            {
                result.DefaultOutputProfile = Output.OutputProfile;
            }

            result.SettingsReadError = Output.SettingsReadError;
            result.Background = Output.Background with
            {
            };
            result.OutputIntentGeneration = Output.Generation;
            return ProjectColorSettingsNormalizer.Normalize(result);
        }
        public ProjectColorPolicyState UpdateKnownValues(ProjectColorSettings settings) => From(settings);
    }
}

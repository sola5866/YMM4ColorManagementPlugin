using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    // ここにはプロジェクトが編集する値だけを置く。
    // 定義と依存先は既存の定義スナップショットに、コンパイル後の計算結果は ColorModel に保持する。
    internal sealed class ProjectTimelineColorSettings
    {
        internal const string FollowProjectOutput = "FollowOutput";
        internal const string ExplicitTimeline = "Explicit";
        [JsonRequired] public string ColorSpaceMode { get; set; } = ExplicitTimeline;
        [JsonRequired] public double SdrPlacementWhiteNits { get; set; } = 100;
        [JsonRequired] public double ToneMappingPeakNits { get; set; } = 1000;
        internal bool FollowsOutput => ColorSpaceMode == FollowProjectOutput;
        internal string ColorSpace
        {
            get
            {
                if (FollowsOutput)
                {
                    return FollowProjectOutput;
                }

                var (scope, id) = PresetReferenceJson.ReadId(ExplicitColorSpace.Definition);
                return scope == DefinitionScope.Catalog ? id switch
                {
                    "bt709-d65-srgb" => "srgb",
                    "bt709-d65-gamma-2.4" => "sdr-bt709",
                    "bt2020-d65-gamma-2.4" => "sdr-bt2020",
                    "bt2020-d65-hlg" => "hdr-bt2100-hlg",
                    "bt2020-d65-pq" => "hdr-bt2100-pq",
                    "bt2020-d65-linear" => "linear-bt2020",
                    _ => "custom"
                } : "custom";
            }
            set
            {
                if (value == FollowProjectOutput)
                {
                    ColorSpaceMode = FollowProjectOutput;
                    return;
                }
                ExplicitColorSpace = CreateColor(value, SdrPlacementWhiteNits);
                ColorSpaceMode = ExplicitTimeline;
            }
        }
        internal static ProjectTimelineColorSpace CreateColor(string profile, double white)
        {
            var id = profile switch
            {
                "srgb" => "bt709-d65-srgb",
                "sdr-bt709" => "bt709-d65-gamma-2.4",
                "sdr-bt2020" => "bt2020-d65-gamma-2.4",
                "hdr-bt2100-hlg" => "bt2020-d65-hlg",
                "hdr-bt2100-pq" => "bt2020-d65-pq",
                "linear-bt2020" => "bt2020-d65-linear",
                _ => throw new InvalidDataException("project-timeline-color-space-unsupported")
            };
            var hlg = profile == "hdr-bt2100-hlg";
            return new()
            {
                Definition = JsonSerializer.SerializeToElement(new
                {
                    scope = "catalog",
                    id
                }),
                ReferenceKind = hlg ? "scene-referred" : "display-referred",
                ReferenceWhiteNits = white,
                NominalPeakNits = hlg ? 1000 : profile == "hdr-bt2100-pq" ? 10000 : white,
                HlgPeakNits = hlg ? 1000 : null,
                HlgSystemGamma = hlg ? 1.2 : null
            };
        }
        [JsonRequired] public ProjectTimelineColorSpace ExplicitColorSpace { get; set; } = new();
        [JsonRequired] public long Generation { get; set; } = 1;

        internal ProjectTimelineColorSettings Clone(bool validate = true)
        {
            if (validate)
            {
                Validate();
            }

            return new()
            {
                ColorSpaceMode = ColorSpaceMode,
                SdrPlacementWhiteNits = SdrPlacementWhiteNits,
                ToneMappingPeakNits = ToneMappingPeakNits,
                ExplicitColorSpace = ExplicitColorSpace.Clone(),
                Generation = Generation
            };
        }
        internal void Validate()
        {
            if (ColorSpaceMode is not (FollowProjectOutput or ExplicitTimeline) ||
                !double.IsFinite(SdrPlacementWhiteNits) || SdrPlacementWhiteNits is < 1 or > 1000 || !double.IsFinite(ToneMappingPeakNits) || ToneMappingPeakNits is < 1 or > 10000 || Generation < 1 || ExplicitColorSpace is null)
            {
                throw new InvalidDataException("project-processing-intent-unsupported");
            }

            ExplicitColorSpace.Validate();
        }
        internal static bool SameValues(ProjectTimelineColorSettings left, ProjectTimelineColorSettings right)
        {
            // 編集中の下書きにもこの比較を使う。妥当性の検証は変更を確定する時点で行う。
            // 画面は無効な途中入力も表示できる。確定せずに破棄することもできる。
            var a = left;
            var b = right;
            if (a.ExplicitColorSpace is null || b.ExplicitColorSpace is null)
            {
                return false;
            }

            bool sameDefinition;
            try
            {
                sameDefinition = PresetReferenceJson.ReadId(a.ExplicitColorSpace.Definition) == PresetReferenceJson.ReadId(b.ExplicitColorSpace.Definition);
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException) { return false; }
            return a.ColorSpaceMode == b.ColorSpaceMode && a.SdrPlacementWhiteNits == b.SdrPlacementWhiteNits && a.ToneMappingPeakNits == b.ToneMappingPeakNits && sameDefinition &&
                a.ExplicitColorSpace.ReferenceKind == b.ExplicitColorSpace.ReferenceKind && a.ExplicitColorSpace.ReferenceWhiteNits == b.ExplicitColorSpace.ReferenceWhiteNits &&
                a.ExplicitColorSpace.NominalPeakNits == b.ExplicitColorSpace.NominalPeakNits && a.ExplicitColorSpace.SceneUnitNits == b.ExplicitColorSpace.SceneUnitNits &&
                a.ExplicitColorSpace.HlgPeakNits == b.ExplicitColorSpace.HlgPeakNits && a.ExplicitColorSpace.HlgSystemGamma == b.ExplicitColorSpace.HlgSystemGamma &&
                (a.ExplicitColorSpace.TransferParameters?.Count ?? 0) == (b.ExplicitColorSpace.TransferParameters?.Count ?? 0) &&
                (a.ExplicitColorSpace.TransferParameters is null || a.ExplicitColorSpace.TransferParameters.All(x => b.ExplicitColorSpace.TransferParameters is { } values && values.TryGetValue(x.Key, out var v) && v == x.Value));
        }

    }

    internal sealed class ProjectTimelineColorSpace
    {
        [JsonRequired] public JsonElement Definition { get; set; } = JsonSerializer.SerializeToElement(new { scope = "catalog", id = "bt2020-d65-linear" });
        [JsonRequired] public string ReferenceKind { get; set; } = "display-referred";
        [JsonRequired] public double ReferenceWhiteNits { get; set; } = 100;
        [JsonRequired] public double NominalPeakNits { get; set; } = 1000;
        public double? SceneUnitNits
        {
            get; set;
        }
        public double? HlgPeakNits
        {
            get; set;
        }
        public double? HlgSystemGamma
        {
            get; set;
        }
        public Dictionary<string, double>? TransferParameters
        {
            get; set;
        }

        internal ProjectRgbSelection? Selection { get; set; }

        internal ProjectRgbSelection ToSelection()
        {
            if (Selection is { } selection)
            {
                return selection;
            }

            var (scope, id) = PresetReferenceJson.ReadId(Definition);
            if (scope != DefinitionScope.Catalog)
            {
                throw new InvalidDataException("project-timeline-color-must-use-catalog");
            }

            var parameters = TransferParameters is not null || HlgPeakNits.HasValue || HlgSystemGamma.HasValue
                ? new ProjectRgbParameters(TransferParameters, HlgPeakNits, HlgSystemGamma) : null;
            return ProjectRgbSelection.FromEncodingId(id) with { Parameters = parameters };
        }

        internal void Validate()
        {
            var reference = PresetReferenceJson.ReadId(Definition);
            if (reference.Scope is not (DefinitionScope.Catalog or DefinitionScope.Project) ||
                ReferenceKind is not ("scene-referred" or "display-referred") ||
                !double.IsFinite(ReferenceWhiteNits) || ReferenceWhiteNits is < 1 or > 1000 ||
                !double.IsFinite(NominalPeakNits) || NominalPeakNits < ReferenceWhiteNits || NominalPeakNits > 10000)
            {
                throw new InvalidDataException("project-timeline-color-space-unsupported");
            }

            _ = Parameters();
        }
        internal EncodingParameters Parameters() => new(ReferenceWhiteNits, TransferParameters,
            SceneUnitNits, HlgPeakNits, HlgSystemGamma);
        internal ProjectTimelineColorSpace Clone()
        {
            Validate();
            var (scope, id) = PresetReferenceJson.ReadId(Definition);
            return new()
            {
                Definition = JsonSerializer.SerializeToElement(new
                {
                    scope = scope == DefinitionScope.Catalog ? "catalog" : "project",
                    id
                }),
                Selection = Selection?.Copy(),
                ReferenceKind = ReferenceKind,
                ReferenceWhiteNits = ReferenceWhiteNits,
                NominalPeakNits = NominalPeakNits,
                SceneUnitNits = SceneUnitNits,
                HlgPeakNits = HlgPeakNits,
                HlgSystemGamma = HlgSystemGamma,
                TransferParameters = TransferParameters is null ? null : new(TransferParameters, StringComparer.Ordinal)
            };
        }
        internal bool IsDefault
        {
            get
            {
                var (scope, id) = PresetReferenceJson.ReadId(Definition);
                return scope == DefinitionScope.Catalog && id == "bt2020-d65-linear" && ReferenceKind == "display-referred" &&
                    ReferenceWhiteNits == 100 && NominalPeakNits == 1000 && SceneUnitNits is null && HlgPeakNits is null && HlgSystemGamma is null &&
                    (TransferParameters is null || TransferParameters.Count == 0);
            }
        }
        internal ColorEncoding CaptureEncoding(ProjectColorDefinitionSnapshot definitions)
        {
            Validate();
            var reference = PresetReferenceJson.ReadReference(Definition, definitions.Catalog, (scope, id) =>
                scope == DefinitionScope.Project && definitions.Project.Documents.TryGetValue(id, out var document)
                    ? document.Reference(scope) : throw new InvalidDataException("project-timeline-definition-missing"));
            return new(reference, Parameters());
        }
        internal ColorEncodingPlan Resolve(ProjectColorDefinitionSnapshot definitions)
            => ResolvePrepared(definitions).Plan;
        internal ResolvedRgbEncodingPlan ResolvePrepared(ProjectColorDefinitionSnapshot definitions)
        {
            var encoding = CaptureEncoding(definitions);
            var reference = encoding.Definition!;
            var dependencies = definitions.View.ResolveDependencies(reference);
            if (TypedColorDefinition.Read(definitions.View.Resolve(reference)) is not EncodingDefinition ||
                dependencies.Any(x => x.Dependencies.Any(d => d.Scope == DefinitionScope.Item) || TypedColorDefinition.Read(x) is CurveTableDefinition))
            {
                throw new InvalidDataException("project-timeline-requires-invertible-rgb-definition");
            }

            var prepared = ResolvedRgbEncodingPlan.Create(definitions.View, reference, encoding.Parameters, ReferenceWhiteNits, NominalPeakNits, requireInverse: true);
            _ = prepared.DescribeActual(
                ReferenceKind == "scene-referred" ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred,
                RgbLuminanceState.Absolute);
            return prepared;
        }
    }
}

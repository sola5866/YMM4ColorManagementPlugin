using System.IO;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    internal sealed record ProjectBackgroundColorSettings
    {
        internal const string Explicit = "Explicit";
        internal const string FollowTimeline = "FollowTimeline";

        internal string ColorSpaceMode { get; set; } = Explicit;
        internal ProjectRgbSelection Color { get; set; } = new("bt709-d65", "srgb");
        internal string ExplicitEncodingId
        {
            get => Color.EncodingId;
            set => Color = ProjectRgbSelection.FromEncodingId(value);
        }

        internal string ProfileSelector
        {
            get => ExplicitEncodingId switch
            {
                "bt709-d65-srgb" => "srgb",
                "bt709-d65-bt709" => "sdr-bt709",
                "bt2020-d65-bt709" => "sdr-bt2020",
                "bt2020-d65-hlg" => "hdr-bt2100-hlg",
                "bt2020-d65-pq" => "hdr-bt2100-pq",
                _ => ExplicitEncodingId
            };
            set
            {
                ColorSpaceMode = Explicit;
                ExplicitEncodingId = value switch
                {
                    "srgb" => "bt709-d65-srgb",
                    "sdr-bt709" => "bt709-d65-bt709",
                    "sdr-bt2020" => "bt2020-d65-bt709",
                    "hdr-bt2100-hlg" => "bt2020-d65-hlg",
                    "hdr-bt2100-pq" => "bt2020-d65-pq",
                    _ => value
                };
            }
        }

        internal static bool SupportsEncoding(string? id) => id is "bt709-d65-srgb" or "bt709-d65-bt709" or "bt2020-d65-bt709"
            or "bt709-d65-gamma-2.4" or "bt2020-d65-gamma-2.4" or "bt2020-d65-hlg" or "bt2020-d65-pq" or "bt2020-d65-linear";

        internal static bool SameValues(ProjectBackgroundColorSettings left, ProjectBackgroundColorSettings right)
            => left.ColorSpaceMode == right.ColorSpaceMode && ProjectRgbSelection.SameValues(left.Color, right.Color);

        internal bool IsValid => ColorSpaceMode is Explicit or FollowTimeline && Color.TransferId.Length != 0;

        internal void Validate()
        {
            if (!IsValid)
            {
                throw new InvalidDataException("project-background-color-space");
            }
        }

        // 追従時はタイムラインカラースペースの定義とパラメーターを引き継ぎ、明示指定時はプロジェクトの SDR 基準白を使う。
        internal ColorEncodingPlan Resolve(ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions, ColorEncodingPlanCache cache)
        {
            if (ColorSpaceMode == FollowTimeline)
            {
                var timeline = settings.SelectTimelineColorSpace();
                return cache.Compile(definitions.View, timeline.CaptureEncoding(definitions).Definition!, timeline.Parameters());
            }
            var explicitColor = Color.CreateColorSpace(settings.DefaultSdrWhiteNits);
            return cache.Compile(definitions.View, explicitColor.CaptureEncoding(definitions).Definition!,
                explicitColor.Parameters(), requireInverse: false);
        }
    }
}

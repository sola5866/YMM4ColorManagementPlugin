using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    internal sealed record ProjectOutputColor
    {
        public ProjectOutputColor(string colorSpaceId, double referenceWhiteNits, double? peakLuminanceNits)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(colorSpaceId);
            if (!double.IsFinite(referenceWhiteNits) || referenceWhiteNits <= 0 ||
                peakLuminanceNits is { } peak && (!double.IsFinite(peak) || peak <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(referenceWhiteNits));
            }

            ColorSpaceId = colorSpaceId;
            ReferenceWhiteNits = referenceWhiteNits;
            PeakLuminanceNits = peakLuminanceNits;
        }

        public string ColorSpaceId
        {
            get;
        }
        public double ReferenceWhiteNits
        {
            get;
        }
        public double? PeakLuminanceNits
        {
            get;
        }
    }

    /// <summary>処理対象のシーンの色設定と、プロジェクト共通の納品設定です。</summary>
    internal sealed record ProjectColorContext
    {
        internal ProjectColorContext(HostObjectId project, long processingGeneration, long outputGeneration,
            RgbColorDescription workingColor, ProjectOutputColor outputColor,
            double? inputSdrWhiteNits = null, RgbColorDescription? outputRgbColor = null, double? timelineHdrTargetPeakNits = null)
        {
            if (!project.IsValid || processingGeneration <= 0 || outputGeneration <= 0)
            {
                throw new ArgumentException("project-color-context-identity-invalid");
            }

            ArgumentNullException.ThrowIfNull(workingColor);
            ArgumentNullException.ThrowIfNull(outputColor);
            if (inputSdrWhiteNits is { } white && (!double.IsFinite(white) || white <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(inputSdrWhiteNits));
            }
            if (timelineHdrTargetPeakNits is { } peak && (!double.IsFinite(peak) || peak <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(timelineHdrTargetPeakNits));
            }

            Project = project;
            ProcessingGeneration = processingGeneration;
            OutputGeneration = outputGeneration;
            WorkingColor = workingColor;
            OutputColor = outputColor;
            InputSdrWhiteNits = inputSdrWhiteNits ?? outputColor.ReferenceWhiteNits;
            OutputRgbColor = outputRgbColor;
            TimelineHdrTargetPeakNits = timelineHdrTargetPeakNits;
        }

        public HostObjectId Project
        {
            get;
        }
        public long ProcessingGeneration
        {
            get;
        }
        public long OutputGeneration
        {
            get;
        }
        public RgbColorDescription WorkingColor
        {
            get;
        }
        public ProjectOutputColor OutputColor
        {
            get;
        }
        /// <summary>相対 SDR 素材を作業空間に配置するときの基準白です。単位は nit です。</summary>
        public double InputSdrWhiteNits
        {
            get;
        }
        /// <summary>処理対象シーンで HDR にトーンマッピングするときの目標ピークです。単位は nit です。</summary>
        public double? TimelineHdrTargetPeakNits
        {
            get;
        }
        /// <summary>プロジェクト出力の RGB 記述です。旧形式の通知では null になることがあります。</summary>
        public RgbColorDescription? OutputRgbColor
        {
            get;
        }
    }
}

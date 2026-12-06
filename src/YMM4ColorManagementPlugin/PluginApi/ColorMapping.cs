namespace YMM4ColorManagementPlugin.PluginApi
{
    public enum ToneMappingKind
    {
        None,
        RgbClip,
        Mobius,
        Ymm4Hlg,
        Ymm4Pq,
    }

    /// <summary>線形 RGB に適用する輝度マッピングとその編集値です。</summary>
    public sealed record ToneMapping
    {
        private ToneMapping(ToneMappingKind kind, double? outputPeakNits = null, double? inputPeakNits = null,
            double? kneeNits = null, double? exposureEv = null, double? highlightSaturationPercent = null)
        {
            Kind = kind;
            OutputPeakNits = outputPeakNits;
            InputPeakNits = inputPeakNits;
            KneeNits = kneeNits;
            ExposureEv = exposureEv;
            HighlightSaturationPercent = highlightSaturationPercent;
        }

        public ToneMappingKind Kind { get; }
        public double? OutputPeakNits { get; }
        public double? InputPeakNits { get; }
        public double? KneeNits { get; }
        public double? ExposureEv { get; }
        public double? HighlightSaturationPercent { get; }

        public static ToneMapping None { get; } = new(ToneMappingKind.None);
        public static ToneMapping Ymm4Hlg { get; } = new(ToneMappingKind.Ymm4Hlg);
        public static ToneMapping Ymm4Pq { get; } = new(ToneMappingKind.Ymm4Pq);

        public static ToneMapping RgbClip(double limitNits)
        {
            RequireNonNegative(limitNits, nameof(limitNits));
            return new(ToneMappingKind.RgbClip, outputPeakNits: limitNits == 0 ? 0 : limitNits);
        }

        public static ToneMapping Mobius(double inputPeakNits, double outputPeakNits, double kneeNits,
            double exposureEv, double highlightSaturationPercent)
        {
            if (!double.IsFinite(inputPeakNits) || inputPeakNits <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(inputPeakNits));
            }

            RequireNonNegative(outputPeakNits, nameof(outputPeakNits));
            RequireNonNegative(kneeNits, nameof(kneeNits));
            var scale = Math.Pow(2, exposureEv);
            if (!double.IsFinite(exposureEv) || !double.IsFinite(scale) || scale <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(exposureEv));
            }

            if (!double.IsFinite(highlightSaturationPercent) || highlightSaturationPercent is < 0 or > 100)
            {
                throw new ArgumentOutOfRangeException(nameof(highlightSaturationPercent));
            }

            return new(ToneMappingKind.Mobius, outputPeakNits == 0 ? 0 : outputPeakNits, inputPeakNits,
                kneeNits == 0 ? 0 : kneeNits, exposureEv == 0 ? 0 : exposureEv,
                highlightSaturationPercent == 0 ? 0 : highlightSaturationPercent);
        }

        private static void RequireNonNegative(double value, string name)
        {
            if (!double.IsFinite(value) || value < 0)
            {
                throw new ArgumentOutOfRangeException(name);
            }
        }
    }

    public enum GamutMappingKind
    {
        None,
        RgbClip,
        LuminancePreservingSoftCompression,
    }

    /// <summary>出力原色の線形 RGB に適用する色域マッピングです。</summary>
    public sealed record GamutMapping
    {
        private GamutMapping(GamutMappingKind kind, double? startPercent = null)
        {
            Kind = kind;
            StartPercent = startPercent;
        }

        public GamutMappingKind Kind { get; }
        public double? StartPercent { get; }

        public static GamutMapping None { get; } = new(GamutMappingKind.None);
        public static GamutMapping RgbClip { get; } = new(GamutMappingKind.RgbClip);

        public static GamutMapping LuminancePreservingSoftCompression(double startPercent = 80)
        {
            if (!double.IsFinite(startPercent) || startPercent is < 0 or > 99)
            {
                throw new ArgumentOutOfRangeException(nameof(startPercent));
            }

            return new(GamutMappingKind.LuminancePreservingSoftCompression, startPercent == 0 ? 0 : startPercent);
        }
    }

    /// <summary>トーンと色域の適用方式です。トーン、色域の順に適用します。</summary>
    public sealed record ColorMapping
    {
        public ColorMapping(ToneMapping tone, GamutMapping gamut)
        {
            Tone = tone ?? throw new ArgumentNullException(nameof(tone));
            Gamut = gamut ?? throw new ArgumentNullException(nameof(gamut));
        }

        public ToneMapping Tone { get; }
        public GamutMapping Gamut { get; }

        public static ColorMapping None { get; } = new(ToneMapping.None, GamutMapping.None);
    }
}

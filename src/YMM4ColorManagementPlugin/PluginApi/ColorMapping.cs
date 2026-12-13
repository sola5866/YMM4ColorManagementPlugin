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
            => Require(TryRgbClip(limitNits));

        /// <summary>RGB クリップの上限を nit で指定します。不正な値には Unsupported と引数名を返します。</summary>
        public static ColorResult<ToneMapping> TryRgbClip(double limitNits)
        {
            if (!double.IsFinite(limitNits) || limitNits < 0)
            {
                return ColorResult<ToneMapping>.FromStatus(ColorStatus.Unsupported, nameof(limitNits));
            }

            return ColorResult<ToneMapping>.Ok(new(ToneMappingKind.RgbClip, outputPeakNits: limitNits == 0 ? 0 : limitNits));
        }

        public static ToneMapping Mobius(double inputPeakNits, double outputPeakNits, double kneeNits,
            double exposureEv, double highlightSaturationPercent)
            => Require(TryMobius(inputPeakNits, outputPeakNits, kneeNits, exposureEv, highlightSaturationPercent));

        /// <summary>Mobius の要求値を作ります。ピークとニーの大小に応じた処理方式は変換時に選びます。</summary>
        /// <returns>数値が範囲外の場合は Unsupported と最初に該当した引数名を返します。</returns>
        public static ColorResult<ToneMapping> TryMobius(double inputPeakNits, double outputPeakNits, double kneeNits,
            double exposureEv, double highlightSaturationPercent)
        {
            if (!double.IsFinite(inputPeakNits) || inputPeakNits <= 0)
            {
                return ColorResult<ToneMapping>.FromStatus(ColorStatus.Unsupported, nameof(inputPeakNits));
            }

            if (!double.IsFinite(outputPeakNits) || outputPeakNits < 0)
            {
                return ColorResult<ToneMapping>.FromStatus(ColorStatus.Unsupported, nameof(outputPeakNits));
            }

            if (!double.IsFinite(kneeNits) || kneeNits < 0)
            {
                return ColorResult<ToneMapping>.FromStatus(ColorStatus.Unsupported, nameof(kneeNits));
            }

            var scale = Math.Pow(2, exposureEv);
            if (!double.IsFinite(exposureEv) || !double.IsFinite(scale) || scale <= 0)
            {
                return ColorResult<ToneMapping>.FromStatus(ColorStatus.Unsupported, nameof(exposureEv));
            }

            if (!double.IsFinite(highlightSaturationPercent) || highlightSaturationPercent is < 0 or > 100)
            {
                return ColorResult<ToneMapping>.FromStatus(ColorStatus.Unsupported, nameof(highlightSaturationPercent));
            }

            return ColorResult<ToneMapping>.Ok(new(ToneMappingKind.Mobius,
                outputPeakNits == 0 ? 0 : outputPeakNits, inputPeakNits,
                kneeNits == 0 ? 0 : kneeNits, exposureEv == 0 ? 0 : exposureEv,
                highlightSaturationPercent == 0 ? 0 : highlightSaturationPercent));
        }

        private static ToneMapping Require(ColorResult<ToneMapping> result)
            => result.TryGet(out var mapping) ? mapping : throw new ArgumentOutOfRangeException(result.Detail);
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
            var result = TryLuminancePreservingSoftCompression(startPercent);
            return result.TryGet(out var mapping) ? mapping : throw new ArgumentOutOfRangeException(result.Detail);
        }

        /// <summary>輝度を保つ色域圧縮の開始点を 0～99 % で指定します。範囲外では Unsupported と引数名を返します。</summary>
        public static ColorResult<GamutMapping> TryLuminancePreservingSoftCompression(double startPercent = 80)
        {
            if (!double.IsFinite(startPercent) || startPercent is < 0 or > 99)
            {
                return ColorResult<GamutMapping>.FromStatus(ColorStatus.Unsupported, nameof(startPercent));
            }

            return ColorResult<GamutMapping>.Ok(new(GamutMappingKind.LuminancePreservingSoftCompression,
                startPercent == 0 ? 0 : startPercent));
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

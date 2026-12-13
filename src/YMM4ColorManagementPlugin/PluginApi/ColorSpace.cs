namespace YMM4ColorManagementPlugin.PluginApi
{
    /// <summary>xy 色度座標です。</summary>
    public readonly record struct Chromaticity
    {
        public Chromaticity(double x, double y)
        {
            if (!double.IsFinite(x))
            {
                throw new ArgumentOutOfRangeException(nameof(x));
            }

            if (!double.IsFinite(y))
            {
                throw new ArgumentOutOfRangeException(nameof(y));
            }

            X = x == 0 ? 0 : x;
            Y = y == 0 ? 0 : y;
        }

        public double X { get; }

        public double Y { get; }
    }

    /// <summary>RGB を解釈する基準の白色点です。</summary>
    public readonly record struct WhitePoint
    {
        public WhitePoint(Chromaticity value)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value.Y, nameof(value));
            Value = value;
        }

        public Chromaticity Value { get; }

        public static WhitePoint D65 { get; } = FromXy(0.3127, 0.3290);

        public static WhitePoint D50 { get; } = FromXy(0.3457, 0.3585);

        public static WhitePoint FromXy(double x, double y) => new(new Chromaticity(x, y));
    }

    /// <summary>赤・緑・青の原色座標です。</summary>
    public readonly record struct RgbPrimaries(Chromaticity Red, Chromaticity Green, Chromaticity Blue)
    {
        public static RgbPrimaries Bt709 { get; } = FromXy(new(0.64, 0.33), new(0.30, 0.60), new(0.15, 0.06));

        public static RgbPrimaries Bt2020 { get; } = FromXy(new(0.708, 0.292), new(0.170, 0.797), new(0.131, 0.046));

        public static RgbPrimaries FromXy(Chromaticity red, Chromaticity green, Chromaticity blue)
            => new(red, green, blue);
    }

    /// <summary>RGB の原色と白色点です。</summary>
    public readonly record struct RgbGamut(RgbPrimaries Primaries, WhitePoint WhitePoint)
    {
        public static RgbGamut Srgb { get; } = new(RgbPrimaries.Bt709, WhitePoint.D65);
    }

    /// <summary>基準白と、線形値 1 に対応する絶対輝度を表します。</summary>
    public sealed record LuminanceDefinition
    {
        private LuminanceDefinition(double? referenceWhiteNits, double? linearUnitNits)
        {
            ReferenceWhiteNits = referenceWhiteNits;
            LinearUnitNits = linearUnitNits;
        }

        public double? ReferenceWhiteNits { get; }

        public double? LinearUnitNits { get; }

        public static LuminanceDefinition RelativeWhite { get; } = new(null, null);

        public static LuminanceDefinition ReferenceWhite(double nits) => Absolute(nits, nits);

        public static LuminanceDefinition Absolute(double referenceWhiteNits, double linearUnitNits)
        {
            if (!double.IsFinite(referenceWhiteNits) || referenceWhiteNits <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(referenceWhiteNits));
            }

            if (!double.IsFinite(linearUnitNits) || linearUnitNits <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(linearUnitNits));
            }

            return new(referenceWhiteNits, linearUnitNits);
        }
    }

    /// <summary>RGB の画素値を解釈するためのカラースペースです。</summary>
    public sealed record ColorSpace
    {
        private ColorSpace(RgbGamut gamut, TransferFunction transfer, LuminanceDefinition luminance)
        {
            Gamut = gamut;
            Transfer = transfer;
            Luminance = luminance;
        }

        public RgbGamut Gamut { get; }
        public RgbPrimaries Primaries => Gamut.Primaries;
        public WhitePoint WhitePoint => Gamut.WhitePoint;
        public TransferFunction Transfer { get; }
        public LuminanceDefinition Luminance { get; }

        public static ColorSpace Rgb(RgbGamut gamut, TransferFunction transfer, LuminanceDefinition luminance)
        {
            ArgumentNullException.ThrowIfNull(transfer);
            ArgumentNullException.ThrowIfNull(luminance);
            if (gamut.WhitePoint.Value.Y <= 0)
            {
                throw new ArgumentException("The gamut requires a valid white point.", nameof(gamut));
            }

            if (transfer.Kind == TransferFunctionKind.Pq && luminance.LinearUnitNits != 10000)
            {
                throw new ArgumentException("PQ requires an absolute linear unit of 10000 nit.", nameof(luminance));
            }

            if (transfer.Kind == TransferFunctionKind.Hlg)
            {
                if (!transfer.UsesRgbGamutLuminance && gamut != new RgbGamut(RgbPrimaries.Bt2020, WhitePoint.D65))
                {
                    throw new ArgumentException("HLG requires the BT.2020/D65 gamut.", nameof(gamut));
                }

                if (luminance.LinearUnitNits != transfer.NominalPeakNits)
                {
                    throw new ArgumentException("The HLG linear unit must match the nominal peak.", nameof(luminance));
                }
            }

            // 行列の可逆性は、変換準備時に実際に使用する演算精度で確認する。
            return new(gamut, transfer, luminance);
        }
    }
}

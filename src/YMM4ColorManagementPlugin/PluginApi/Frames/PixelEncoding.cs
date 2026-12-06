namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>画素の色情報です。数値変換の計画や表示方針は別に扱います。
    /// UnitNits があれば、白とピークは nit 値を保持します。指定がなければ相対値として扱います。</summary>
    internal sealed record PixelEncoding
    {
        public PixelEncoding(ColorPrimaries primaries, ColorTransfer transfer, ColorMatrix matrix,
            ColorRange range, double referenceWhite, double nominalPeak, double? unitNits,
            AlphaMode alpha, bool allowsNegative, bool allowsOverRange, bool rejectsNonFinite)
        {
            if (!Enum.IsDefined(primaries) || primaries == ColorPrimaries.Unknown ||
                !Enum.IsDefined(transfer) || transfer == ColorTransfer.Unknown ||
                !Enum.IsDefined(matrix) || matrix == ColorMatrix.Unknown ||
                !Enum.IsDefined(range) || range == ColorRange.Unknown || !Enum.IsDefined(alpha))
            {
                throw new ArgumentOutOfRangeException(nameof(primaries));
            }

            if (!double.IsFinite(referenceWhite) || referenceWhite <= 0 ||
                !double.IsFinite(nominalPeak) || nominalPeak <= 0 ||
                unitNits is { } unit && (!double.IsFinite(unit) || unit <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(referenceWhite));
            }

            Primaries = primaries;
            Transfer = transfer;
            Matrix = matrix;
            Range = range;
            ReferenceWhite = referenceWhite;
            NominalPeak = nominalPeak;
            UnitNits = unitNits;
            Alpha = alpha;
            AllowsNegative = allowsNegative;
            AllowsOverRange = allowsOverRange;
            RejectsNonFinite = rejectsNonFinite;
        }
        public ColorPrimaries Primaries
        {
            get;
        }
        public ColorTransfer Transfer
        {
            get;
        }
        public ColorMatrix Matrix
        {
            get;
        }
        public ColorRange Range
        {
            get;
        }
        public double ReferenceWhite
        {
            get;
        }
        public double NominalPeak
        {
            get;
        }
        public double? ReferenceWhiteNits => UnitNits is null ? null : ReferenceWhite;
        public double? NominalPeakNits => UnitNits is null ? null : NominalPeak;
        /// <summary>線形値の正規化単位です。オプションの RGB 契約では逆伝達と必要な OOTF の後に適用します。符号化されたコード値に直接適用しません。</summary>
        public double? UnitNits
        {
            get;
        }
        public AlphaMode Alpha
        {
            get;
        }
        public bool AllowsNegative
        {
            get;
        }
        public bool AllowsOverRange
        {
            get;
        }
        public bool RejectsNonFinite
        {
            get;
        }
    }
}

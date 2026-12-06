namespace YMM4ColorManagementPlugin.PluginApi
{
    public enum TransferFunctionKind
    {
        Linear,
        Srgb,
        Pq,
        Gamma,
        Hlg,
        Sampled,
        Bt709,
    }

    /// <summary>符号値と、復号後の線形値の対応です。</summary>
    public readonly record struct TransferSample(double Encoded, double Linear);

    /// <summary>RGB の符号値と線形値の関係を定義します。</summary>
    public sealed record TransferFunction
    {
        private readonly TransferSample[] samples;

        private TransferFunction(TransferFunctionKind kind, double? decodingExponent = null,
            double? nominalPeakNits = null, double? systemGamma = null, TransferSample[]? samples = null)
        {
            Kind = kind;
            DecodingExponent = decodingExponent;
            NominalPeakNits = nominalPeakNits;
            SystemGamma = systemGamma;
            this.samples = samples ?? [];
            DecodeSamples = Array.AsReadOnly(this.samples);
        }

        public TransferFunctionKind Kind { get; }

        public double? DecodingExponent { get; }

        public double? NominalPeakNits { get; }

        public double? SystemGamma { get; }

        public IReadOnlyList<TransferSample> DecodeSamples { get; }

        public static TransferFunction Linear { get; } = new(TransferFunctionKind.Linear);

        public static TransferFunction Srgb { get; } = new(TransferFunctionKind.Srgb);

        public static TransferFunction Bt709 { get; } = new(TransferFunctionKind.Bt709);

        public static TransferFunction Pq { get; } = new(TransferFunctionKind.Pq);

        public static TransferFunction Gamma(double decodingExponent)
        {
            if (!double.IsFinite(decodingExponent) || decodingExponent <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(decodingExponent));
            }

            return new(TransferFunctionKind.Gamma, decodingExponent: decodingExponent);
        }

        public static TransferFunction Hlg(double nominalPeakNits, double systemGamma)
        {
            if (!double.IsFinite(nominalPeakNits) || nominalPeakNits <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(nominalPeakNits));
            }

            if (!double.IsFinite(systemGamma) || systemGamma <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(systemGamma));
            }

            return new(TransferFunctionKind.Hlg, nominalPeakNits: nominalPeakNits, systemGamma: systemGamma);
        }

        /// <summary>両軸が厳密に増加する点を保持します。点の間は線形補間、外側は端区間の一次延長で解釈します。</summary>
        public static TransferFunction FromDecodeSamples(IEnumerable<TransferSample> samples)
        {
            ArgumentNullException.ThrowIfNull(samples);
            var points = samples.Select(p => new TransferSample(p.Encoded == 0 ? 0 : p.Encoded,
                p.Linear == 0 ? 0 : p.Linear)).ToArray();
            if (points.Length < 2)
            {
                throw new ArgumentException("At least two samples are required.", nameof(samples));
            }

            for (var index = 0; index < points.Length; index++)
            {
                var point = points[index];
                if (!double.IsFinite(point.Encoded) || !double.IsFinite(point.Linear))
                {
                    throw new ArgumentException("Samples must be finite.", nameof(samples));
                }

                if (index > 0 && (point.Encoded <= points[index - 1].Encoded || point.Linear <= points[index - 1].Linear))
                {
                    throw new ArgumentException("Both sample axes must increase strictly.", nameof(samples));
                }
            }

            return new(TransferFunctionKind.Sampled, samples: points);
        }

        public bool Equals(TransferFunction? other)
        {
            return ReferenceEquals(this, other) ||
                other is not null && Kind == other.Kind && DecodingExponent == other.DecodingExponent &&
                NominalPeakNits == other.NominalPeakNits && SystemGamma == other.SystemGamma &&
                samples.AsSpan().SequenceEqual(other.samples);
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Kind);
            hash.Add(DecodingExponent);
            hash.Add(NominalPeakNits);
            hash.Add(SystemGamma);
            foreach (var sample in samples)
            {
                hash.Add(sample);
            }

            return hash.ToHashCode();
        }
    }
}

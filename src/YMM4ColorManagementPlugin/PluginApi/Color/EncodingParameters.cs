using System.Collections.ObjectModel;

namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>数値計算を準備するための変更不可の設定です。元の色定義の識別情報や GPU 状態とは別に扱います。</summary>
    internal sealed class EncodingParameters
    {
        public EncodingParameters(double sdrWhiteNits = 100,
            IReadOnlyDictionary<string, double>? transferParameters = null,
            double? sceneUnitNits = null, double? hlgPeakNits = null, double? hlgSystemGamma = null)
        {
            RequirePositive(sdrWhiteNits, nameof(sdrWhiteNits));
            if (sceneUnitNits is { } scene)
            {
                RequirePositive(scene, nameof(sceneUnitNits));
            }

            if (hlgPeakNits is { } peak)
            {
                RequirePositive(peak, nameof(hlgPeakNits));
            }

            if (hlgSystemGamma is { } gamma)
            {
                RequirePositive(gamma, nameof(hlgSystemGamma));
            }

            var values = new Dictionary<string, double>(StringComparer.Ordinal);
            if (transferParameters is not null)
            {
                foreach (var (name, value) in transferParameters)
                {
                    if (string.IsNullOrWhiteSpace(name) || System.Text.Encoding.UTF8.GetByteCount(name) > 128 || !double.IsFinite(value))
                    {
                        throw new ArgumentException("color-encoding-parameter-invalid", nameof(transferParameters));
                    }

                    if (!values.TryAdd(name, value))
                    {
                        throw new ArgumentException("color-encoding-parameter-duplicate", nameof(transferParameters));
                    }

                    if (values.Count > 4096)
                    {
                        throw new ArgumentException("color-encoding-parameter-limit", nameof(transferParameters));
                    }
                }
            }

            SdrWhiteNits = sdrWhiteNits;
            SceneUnitNits = sceneUnitNits;
            HlgPeakNits = hlgPeakNits;
            HlgSystemGamma = hlgSystemGamma;
            TransferParameters = new ReadOnlyDictionary<string, double>(values);
        }
        public double SdrWhiteNits
        {
            get;
        }
        public double? SceneUnitNits
        {
            get;
        }
        public double? HlgPeakNits
        {
            get;
        }
        public double? HlgSystemGamma
        {
            get;
        }
        public IReadOnlyDictionary<string, double> TransferParameters
        {
            get;
        }

        // 準備済みの数値との照合では +0 と -0 を区別する。
        internal bool MatchExactly(EncodingParameters other)
        {
            if (ReferenceEquals(this, other))
            {
                return true;
            }

            if (Bits(SdrWhiteNits) != Bits(other.SdrWhiteNits)
                || NullableBits(SceneUnitNits) != NullableBits(other.SceneUnitNits)
                || NullableBits(HlgPeakNits) != NullableBits(other.HlgPeakNits)
                || NullableBits(HlgSystemGamma) != NullableBits(other.HlgSystemGamma)
                || TransferParameters.Count != other.TransferParameters.Count)
            {
                return false;
            }

            foreach (var (name, value) in TransferParameters)
            {
                if (!other.TransferParameters.TryGetValue(name, out var observed) || Bits(value) != Bits(observed))
                {
                    return false;
                }
            }

            return true;
        }

        internal int GetExactHashCode()
        {
            int transferHash = 0;
            foreach (var (name, value) in TransferParameters)
            {
                transferHash ^= HashCode.Combine(StringComparer.Ordinal.GetHashCode(name), Bits(value));
            }

            return HashCode.Combine(Bits(SdrWhiteNits), NullableBits(SceneUnitNits), NullableBits(HlgPeakNits),
                NullableBits(HlgSystemGamma), TransferParameters.Count, transferHash);
        }

        private static long Bits(double value) => BitConverter.DoubleToInt64Bits(value);
        private static long? NullableBits(double? value) => value is { } number ? Bits(number) : null;

        private static void RequirePositive(double value, string name)
        {
            if (!double.IsFinite(value) || value <= 0)
            {
                throw new ArgumentOutOfRangeException(name, "color-encoding-positive-value-required");
            }
        }
    }
}

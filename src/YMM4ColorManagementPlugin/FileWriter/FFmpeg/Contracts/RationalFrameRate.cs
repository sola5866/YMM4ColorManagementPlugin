using System.Numerics;
using System.Text.Json.Serialization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Contracts
{
    /// <summary>正のフレームレートを有理数で正確に表します。出力フレームの時刻を含む区間の入力フレームを選びます。</summary>
    internal readonly record struct RationalFrameRate
    {
        public int Numerator
        {
            get;
        }
        public int Denominator
        {
            get;
        }
        [JsonConstructor]
        public RationalFrameRate(int numerator, int denominator)
        {
            if (numerator <= 0 || denominator <= 0)
            {
                throw new FormatException("Frame rate must be positive.");
            }

            int gcd = (int)BigInteger.GreatestCommonDivisor(numerator, denominator);
            Numerator = numerator / gcd;
            Denominator = denominator / gcd;
        }
        public override string ToString() => $"{Numerator}/{Denominator}";
        internal long OutputCount(long inputCount, RationalFrameRate output)
        {
            if (inputCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(inputCount));
            }

            return Ceiling((BigInteger)inputCount * output.Numerator * Denominator,
                (BigInteger)output.Denominator * Numerator);
        }
        internal long SourceIndex(long outputIndex, RationalFrameRate output)
        {
            if (outputIndex < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(outputIndex));
            }

            return checked((long)((BigInteger)outputIndex * Numerator * output.Denominator /
                ((BigInteger)Denominator * output.Numerator)));
        }
        internal long AudioSamples(long inputCount, int sampleRate)
        {
            if (inputCount < 0 || sampleRate <= 0)
            {
                throw new ArgumentOutOfRangeException();
            }

            return Ceiling((BigInteger)inputCount * Denominator * sampleRate, Numerator);
        }
        private static long Ceiling(BigInteger value, BigInteger divisor) => checked((long)((value + divisor - 1) / divisor));
    }
}

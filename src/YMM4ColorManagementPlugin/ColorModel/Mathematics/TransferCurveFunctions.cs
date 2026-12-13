using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Mathematics
{
    /// <summary>組み込み伝達関数の単チャンネル演算。PQ は nit、HLG は OOTF 適用前のシーン値を扱います。</summary>
    internal static class TransferCurveFunctions
    {
        private const double HlgA = 0.17883277, HlgB = 0.28466892, HlgC = 0.55991073;
        private static readonly double HlgPeak = (Math.Exp((1 - HlgC) / HlgA) + HlgB) / 12;
        private static readonly double HlgSlope = Math.Exp((1 - HlgC) / HlgA) / (12 * HlgA);
        private const double PqM1 = 0.1593017578125, PqM2 = 78.84375;
        private const double PqC1 = 0.8359375, PqC2 = 18.8515625, PqC3 = 18.6875;
        private const double PqSlope = 0.10466623306274414;

        internal static double Decode(TransferFunctionKind kind, double x, double gamma = 1)
        {
            var a = Math.Abs(x);
            return kind switch
            {
                TransferFunctionKind.Linear => x,
                TransferFunctionKind.Gamma => Math.Sign(x) * Math.Pow(a, gamma),
                TransferFunctionKind.Srgb => a <= 0.04045 ? x / 12.92 : Math.Sign(x) * Math.Pow((a + 0.055) / 1.055, 2.4),
                TransferFunctionKind.Bt709 or TransferFunctionKind.Bt709Scene =>
                    a < 0.081 ? x / 4.5 : Math.Sign(x) * Math.Pow((a + 0.099) / 1.099, 1 / 0.45),
                TransferFunctionKind.Pq => DecodePq(x),
                TransferFunctionKind.Hlg or TransferFunctionKind.HlgScene => Math.Sign(x) * (a <= 0.5 ? a * a / 3 :
                    a <= 1 ? (Math.Exp((a - HlgC) / HlgA) + HlgB) / 12 : HlgPeak + HlgSlope * (a - 1)),
                TransferFunctionKind.AppleLog => x < 0 ? -0.05641088 :
                    x < 0.20855531595464202 ? Math.Sqrt(x / 47.28711236) - 0.05641088 :
                    Math.Pow(2, (x - 0.69336945) / 0.08550479) - 0.00964052,
                TransferFunctionKind.CanonLog3 => 0.9 * (x < 0.097465473 ?
                    -(Math.Pow(10, (0.12783901 - x) / 0.36726845) - 1) / 14.98325 :
                    x <= 0.15277891 ? (x - 0.12512219) / 1.9754798 :
                    (Math.Pow(10, (x - 0.12240537) / 0.36726845) - 1) / 14.98325),
                TransferFunctionKind.FujifilmFLog2 => x < 0.100686685370811 ? (x - 0.092864) / 8.799461 :
                    (Math.Pow(10, (x - 0.384316) / 0.245281) - 0.064829) / 5.555556,
                TransferFunctionKind.NikonNLog => DecodeNLog(x * 1023),
                TransferFunctionKind.PanasonicVLog => x < 0.181 ? (x - 0.125) / 5.6 :
                    Math.Pow(10, (x - 0.598206) / 0.241514) - 0.00873,
                TransferFunctionKind.SonySLog3 => x * 1023 < 171.2102946929 ?
                    (x * 1023 - 95) * 0.01125 / (171.2102946929 - 95) : 0.19 * Math.Pow(10, (x * 1023 - 420) / 261.5) - 0.01,
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }

        internal static double Encode(TransferFunctionKind kind, double x, double gamma = 1)
        {
            var a = Math.Abs(x);
            return kind switch
            {
                TransferFunctionKind.Linear => x,
                TransferFunctionKind.Gamma => Math.Sign(x) * Math.Pow(a, 1 / gamma),
                TransferFunctionKind.Srgb => a <= 0.0031308 ? 12.92 * x : Math.Sign(x) * (1.055 * Math.Pow(a, 1 / 2.4) - 0.055),
                TransferFunctionKind.Bt709 or TransferFunctionKind.Bt709Scene =>
                    a < 0.018 ? 4.5 * x : Math.Sign(x) * (1.099 * Math.Pow(a, 0.45) - 0.099),
                TransferFunctionKind.Pq => EncodePq(x),
                TransferFunctionKind.Hlg or TransferFunctionKind.HlgScene => Math.Sign(x) * (a <= 1.0 / 12 ? Math.Sqrt(3 * a) :
                    a <= HlgPeak ? HlgA * Math.Log(12 * a - HlgB) + HlgC : 1 + (a - HlgPeak) / HlgSlope),
                TransferFunctionKind.AppleLog => x < -0.05641088 ? 0 : x < 0.01 ? 47.28711236 * Math.Pow(x + 0.05641088, 2) :
                    0.08550479 * Math.Log2(x + 0.00964052) + 0.69336945,
                TransferFunctionKind.CanonLog3 => x < -0.0126 ? -0.36726845 * Math.Log10(1 - 14.98325 * (x / 0.9)) + 0.12783901 :
                    x <= 0.0126 ? 1.9754798 * (x / 0.9) + 0.12512219 : 0.36726845 * Math.Log10(14.98325 * (x / 0.9) + 1) + 0.12240537,
                TransferFunctionKind.FujifilmFLog2 => x < 0.000889 ? 8.799461 * x + 0.092864 :
                    0.245281 * Math.Log10(5.555556 * x + 0.064829) + 0.384316,
                TransferFunctionKind.NikonNLog => x < 0.328 ? 650 * Math.Sign(x + 0.0075) * Math.Pow(Math.Abs(x + 0.0075), 1.0 / 3) / 1023 :
                    (150 * Math.Log(x) + 619) / 1023,
                TransferFunctionKind.PanasonicVLog => x < 0.01 ? 5.6 * x + 0.125 : 0.241514 * Math.Log10(x + 0.00873) + 0.598206,
                TransferFunctionKind.SonySLog3 => x < 0.01125 ? (x * (171.2102946929 - 95) / 0.01125 + 95) / 1023 :
                    (420 + 261.5 * Math.Log10((x + 0.01) / 0.19)) / 1023,
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }

        private static double DecodeNLog(double code)
        {
            var v = code / 650;
            return code < 452 ? v * v * v - 0.0075 : Math.Exp((code - 619) / 150);
        }

        private static double DecodePq(double x)
        {
            if (x == 0)
            {
                return 0;
            }

            var a = Math.Abs(x);
            if (a > 1)
            {
                return Math.Sign(x) * 10000 * (1 + (a - 1) / PqSlope);
            }

            var p = Math.Pow(a, 1 / PqM2);
            return Math.Sign(x) * 10000 * Math.Pow(Math.Max(p - PqC1, 0) / (PqC2 - PqC3 * p), 1 / PqM1);
        }

        private static double EncodePq(double x)
        {
            if (x == 0)
            {
                return 0;
            }

            var a = Math.Abs(x) / 10000;
            if (a > 1)
            {
                return Math.Sign(x) * (1 + (a - 1) * PqSlope);
            }

            var p = Math.Pow(a, PqM1);
            return Math.Sign(x) * Math.Pow((PqC1 + PqC2 * p) / (1 + PqC3 * p), PqM2);
        }
    }
}

using YMM4ColorManagementPlugin.ColorModel.Presets;
namespace YMM4ColorManagementPlugin.ColorModel.Mathematics
{
    /// <summary>プリセットの伝達関数を成分ごとに評価します。HLG の表示側の OOTF は呼び出し側で適用します。</summary>
    internal static class TransferCurveMath
    {
        public static double HlgSystemGammaFromPeak(double peakNits)
            => HlgDisplayParameters.SystemGammaFromPeak(peakNits);

        // PQ は 10000 nit を線形値 1 とする。絶対輝度が必要な呼び出し側はこの単位から換算する。
        public static double Decode(double encoded, TransferPreset preset, IReadOnlyDictionary<string, double>? values = null) =>
            preset.Curve switch
            {
                TransferCurveKind.Linear => encoded,
                TransferCurveKind.Bt709 => Signed(encoded, value => value < 0.081 ? value / 4.5 : Math.Pow((value + 0.099) / 1.099, 1 / 0.45)),
                TransferCurveKind.Srgb => Signed(encoded, value => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4)),
                TransferCurveKind.Gamma => Signed(encoded, value => Math.Pow(value, ResolveGamma(preset, values))),
                TransferCurveKind.Pq => DecodePq(encoded),
                TransferCurveKind.Hlg => DecodeHlg(encoded),
                _ => throw new ArgumentOutOfRangeException(nameof(preset)),
            };

        public static double Encode(double linear, TransferPreset preset, IReadOnlyDictionary<string, double>? values = null) =>
            preset.Curve switch
            {
                TransferCurveKind.Linear => linear,
                TransferCurveKind.Bt709 => Signed(linear, value => value < 0.018 ? 4.5 * value : 1.099 * Math.Pow(value, 0.45) - 0.099),
                TransferCurveKind.Srgb => Signed(linear, value => value <= 0.0031308 ? 12.92 * value : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055),
                TransferCurveKind.Gamma => Signed(linear, value => Math.Pow(value, 1 / ResolveGamma(preset, values))),
                TransferCurveKind.Pq => EncodePq(linear),
                TransferCurveKind.Hlg => EncodeHlg(linear),
                _ => throw new ArgumentOutOfRangeException(nameof(preset)),
            };

        private static double ResolveGamma(TransferPreset preset, IReadOnlyDictionary<string, double>? values)
        {
            var definition = preset.Parameters.Single(parameter => parameter.Id.Equals("gamma", StringComparison.OrdinalIgnoreCase));
            var value = values is not null && values.TryGetValue(definition.Id, out var configured)
                ? configured
                : definition.Default;
            if (!double.IsFinite(value) || value < definition.Minimum || value > definition.Maximum)
            {
                throw new ArgumentOutOfRangeException(nameof(values), value, $"Gamma must be between {definition.Minimum} and {definition.Maximum}.");
            }

            return value;
        }

        private static double DecodePq(double encoded)
        {
            const double m1 = 2610.0 / 16384.0;
            const double m2 = 2523.0 / 32.0;
            const double c1 = 3424.0 / 4096.0;
            const double c2 = 2413.0 / 128.0;
            const double c3 = 2392.0 / 128.0;
            var signal = Math.Clamp(encoded, 0, 1);
            var power = Math.Pow(signal, 1 / m2);
            return Math.Pow(Math.Max(power - c1, 0) / (c2 - c3 * power), 1 / m1);
        }

        private static double EncodePq(double linear)
        {
            const double m1 = 2610.0 / 16384.0;
            const double m2 = 2523.0 / 32.0;
            const double c1 = 3424.0 / 4096.0;
            const double c2 = 2413.0 / 128.0;
            const double c3 = 2392.0 / 128.0;
            var power = Math.Pow(Math.Clamp(linear, 0, 1), m1);
            return Math.Pow((c1 + c2 * power) / (1 + c3 * power), m2);
        }

        private static double DecodeHlg(double encoded)
        {
            const double a = 0.17883277;
            const double b = 0.28466892;
            const double c = 0.55991073;
            var signal = Math.Max(encoded, 0);
            return signal <= 0.5
                ? signal * signal / 3.0
                : (Math.Exp((signal - c) / a) + b) / 12.0;
        }

        private static double EncodeHlg(double linear)
        {
            const double a = 0.17883277;
            const double b = 0.28466892;
            const double c = 0.55991073;
            var value = Math.Max(linear, 0);
            return value <= 1.0 / 12.0
                ? Math.Sqrt(3.0 * value)
                : a * Math.Log(12.0 * value - b) + c;
        }

        // SDR の曲線を負側にも拡張するため、絶対値で計算した結果に元の符号を戻す。
        private static double Signed(double value, Func<double, double> transform) =>
            Math.CopySign(transform(Math.Abs(value)), value);
    }
}

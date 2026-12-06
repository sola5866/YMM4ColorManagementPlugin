using System.Numerics;

namespace YMM4ColorManagementPlugin.ColorModel.Mathematics
{
    /// <summary>BT.2390 の肩部と黒補正を適用し、入力の輝度を出力の黒からピークまでに写します。</summary>
    internal static class Bt2390ToneMapping
    {
        private const double M1 = 2610.0 / 16384.0;
        private const double M2 = 2523.0 / 32.0;
        private const double C1 = 3424.0 / 4096.0;
        private const double C2 = 2413.0 / 128.0;
        private const double C3 = 2392.0 / 128.0;

        public static bool TryCreateParameters(
            double sourcePeakNits,
            double targetPeakNits,
            out Bt2390ToneMappingParameters parameters,
            double sourceBlackNits = 0,
            double targetBlackNits = 0)
        {
            parameters = default;
            if (!IsValidLuminance(sourcePeakNits)
                || !IsValidLuminance(targetPeakNits)
                || sourcePeakNits > 10000
                || targetPeakNits > 10000
                || !IsValidBlack(sourceBlackNits, sourcePeakNits)
                || !IsValidBlack(targetBlackNits, targetPeakNits))
            {
                return false;
            }

            // 入力の黒を 0、ピークを 1 とする PQ 区間で、出力の黒とピークの位置を求める。
            var sourceBlackPq = EncodePq(sourceBlackNits);
            var sourcePeakPq = EncodePq(sourcePeakNits);
            var denominator = sourcePeakPq - sourceBlackPq;
            var minimumLuminance = (EncodePq(targetBlackNits) - sourceBlackPq) / denominator;
            var maximumLuminance = (EncodePq(targetPeakNits) - sourceBlackPq) / denominator;
            var kneeStart = 1.5 * maximumLuminance - 0.5;
            if (!double.IsFinite(minimumLuminance) || !double.IsFinite(maximumLuminance)
                || maximumLuminance < 1.0 / 3.0
                || (float)sourcePeakPq <= (float)sourceBlackPq
                || !float.IsFinite((float)minimumLuminance) || !float.IsFinite((float)maximumLuminance))
            {
                return false;
            }

            parameters = new(
                sourcePeakNits,
                targetPeakNits,
                sourceBlackNits,
                targetBlackNits,
                sourceBlackPq,
                sourcePeakPq,
                minimumLuminance,
                maximumLuminance,
                kneeStart);
            return true;
        }

        public static double MapLuminance(double luminanceNits, in Bt2390ToneMappingParameters parameters)
        {
            if (!double.IsFinite(luminanceNits))
            {
                return 0;
            }

            return EvaluateLuminance(luminanceNits, parameters);
        }

        // RGBv2 の評価はこの入口を使う。互換経路のように非有限の入力をゼロに置き換えない。
        internal static double EvaluateLuminance(double luminanceNits, in Bt2390ToneMappingParameters parameters)
        {
            var clamped = Math.Max(luminanceNits, parameters.SourceBlackNits);
            var e1 = (EncodePq(clamped) - parameters.SourceBlackPq)
                / (parameters.SourcePeakPq - parameters.SourceBlackPq);
            var e2 = MapShoulder(e1, parameters.MaximumLuminance, parameters.CompressionDelta);

            var oneMinusE2 = 1 - e2;
            var correction = parameters.MinimumLuminance == 0 ? 0
                : parameters.MinimumLuminance * oneMinusE2 * oneMinusE2 * oneMinusE2 * oneMinusE2;
            var e3 = e2 + correction;
            var e4 = e3 * (parameters.SourcePeakPq - parameters.SourceBlackPq) + parameters.SourceBlackPq;
            return Math.Clamp(DecodePq(e4), parameters.TargetBlackNits, parameters.TargetPeakNits);
        }

        internal static double MapShoulder(double e1, double maximumLuminance, double delta)
        {
            // 肩部の長さは丸め済みの開始点から引き算せず、圧縮量から求める。
            // 圧縮しない場合も、呼び出し元で黒補正を適用する。
            if (delta <= 0)
            {
                return e1;
            }

            var distance = 1 - e1;
            if (distance >= 1.5 * delta)
            {
                return e1;
            }

            if (distance <= 0)
            {
                return maximumLuminance;
            }

            var normalizedDistance = distance / (1.5 * delta);
            return maximumLuminance - 0.5 * delta * normalizedDistance * normalizedDistance * normalizedDistance;
        }

        public static Vector4 TransformPremultipliedLinearBt2020(
            Vector4 pixel,
            in Bt2390ToneMappingParameters parameters)
        {
            if (!IsFinite(pixel))
            {
                return Vector4.Zero;
            }

            var alpha = Math.Clamp(pixel.W, 0, 1);
            if (alpha <= 0)
            {
                return Vector4.Zero;
            }

            // アルファの乗算を外して輝度を計算する。線形 BT.2020 の値 1 は 100 nit に対応する。
            var straight = new Vector3(pixel.X / alpha, pixel.Y / alpha, pixel.Z / alpha);
            var luminanceNits = 100.0 * Vector3.Dot(straight, new Vector3(0.2627f, 0.6780f, 0.0593f));
            if (!double.IsFinite(luminanceNits) || luminanceNits < 0)
            {
                return new Vector4(0, 0, 0, alpha);
            }

            if (luminanceNits <= 1e-8)
            {
                var black = (float)(parameters.TargetBlackNits / 100.0);
                return new Vector4(black * alpha, black * alpha, black * alpha, alpha);
            }

            var scale = (float)(MapLuminance(luminanceNits, parameters) / luminanceNits);
            return new Vector4(straight * scale * alpha, alpha);
        }

        internal static double EncodePq(double luminanceNits)
        {
            var y = Math.Pow(Math.Clamp(luminanceNits / 10000.0, 0, 1), M1);
            return Math.Pow((C1 + C2 * y) / (1 + C3 * y), M2);
        }

        internal static double DecodePq(double encoded)
        {
            var e = Math.Pow(Math.Clamp(encoded, 0, 1), 1 / M2);
            var numerator = Math.Max(e - C1, 0);
            var denominator = C2 - C3 * e;
            return 10000.0 * Math.Pow(numerator / denominator, 1 / M1);
        }

        private static bool IsValidLuminance(double value) => value > 0 && double.IsFinite(value);
        private static bool IsValidBlack(double value, double peak) => value >= 0 && value < peak && double.IsFinite(value);
        private static bool IsFinite(Vector4 value) =>
            float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);
    }
}

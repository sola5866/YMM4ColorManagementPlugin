using System.Diagnostics.CodeAnalysis;

#if YMM4_CST_STANDALONE
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing
#elif YMM4_WRITER_STANDALONE
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.ColorTransform
#else
namespace YMM4ColorManagementPlugin.ColorModel.Mathematics
#endif
{

    /// <summary>nit 指定のピークとニーを、アルファを外した線形 RGB の値 1 が 100 nit となる単位に換算し、係数を作ります。</summary>
    internal sealed record MobiusToneMappingPlan
    {
        internal MobiusToneMappingPlan(float peak, float output, float knee, float scale, float coefficient, float channelMix, int mode)
        {
            Peak = peak;
            Output = output;
            Knee = knee;
            Scale = scale;
            Coefficient = coefficient;
            ChannelMix = channelMix;
            Mode = mode;
        }

        public float Peak
        {
            get;
        }
        public float Output
        {
            get;
        }
        public float Knee
        {
            get;
        }
        public float Scale
        {
            get;
        }
        public float Coefficient
        {
            get;
        }
        public float ChannelMix
        {
            get;
        }
        public int Mode
        {
            get;
        }
        internal bool Compress => Mode != 0;

        /// <summary>線形 RGB の各成分をゼロから指定のピークまでの範囲に制限します。</summary>
        public static MobiusToneMappingPlan CreateRgbClip(double outputNits)
            => TryCreateRgbClip(outputNits, out var plan, out var error) ? plan : throw new ArgumentException(error);

        internal static bool TryCreateRgbClip(double outputNits,
            [NotNullWhen(true)] out MobiusToneMappingPlan? plan, [NotNullWhen(false)] out string? error)
        {
            plan = null;
            if (!double.IsFinite(outputNits) || outputNits < 0)
            {
                error = "cst-rgb-clip-invalid-peak";
                return false;
            }

            var output = (float)(outputNits / 100);
            if (!float.IsFinite(output) || outputNits > 0 && output <= 0)
            {
                error = "cst-rgb-clip-peak-outside-float32";
                return false;
            }

            plan = new(0, output, 0, 1, 0, 1, 3);
            error = null;
            return true;
        }

        /// <summary>入力のピーク・倍率・出力のピークから、線形 RGB の変換を準備します。</summary>
        public static MobiusToneMappingPlan Create(double peakNits, double outputNits, double kneeNits,
            double scale, double channelMix)
            => TryCreate(peakNits, outputNits, kneeNits, scale, channelMix, out var plan, out var error)
                ? plan : throw new ArgumentException(error);

        internal static bool TryCreate(double peakNits, double outputNits, double kneeNits, double scale, double channelMix,
            [NotNullWhen(true)] out MobiusToneMappingPlan? plan, [NotNullWhen(false)] out string? error)
        {
            plan = null;
            if (!double.IsFinite(peakNits) || peakNits <= 0 || !double.IsFinite(outputNits) || outputNits < 0
                || !double.IsFinite(kneeNits) || kneeNits < 0 || !double.IsFinite(scale) || scale < 0
                || !double.IsFinite(channelMix) || channelMix < 0 || channelMix > 1)
            {
                error = "cst-mobius-invalid-parameters";
                return false;
            }

            // 出力ピーク 0 は、負値を含む全成分を黒へクリップする指定。
            if (outputNits == 0)
            {
                return TryCreateRgbClip(0, out plan, out error);
            }

            var peak = scale * (peakNits / 100);
            var output = outputNits / 100;
            var knee = kneeNits / 100;
            if (!double.IsFinite(peak))
            {
                error = "cst-mobius-scaled-peak-overflow";
                return false;
            }

            // ニーより下の符号付き成分にも手動倍率が掛かるため、肩部とは別に FP32 の範囲を確認する。
            if (65504d * scale * 1.00001 > float.MaxValue)
            {
                error = "cst-mobius-scale-outside-float32";
                return false;
            }

            error = "cst-mobius-parameters-outside-float32";
            var scale32 = (float)scale;
            var mix32 = (float)channelMix;
            if (scale > 0 && scale32 == 0 || channelMix > 0 && mix32 == 0)
            {
                return false;
            }

            // 圧縮しない場合は倍率だけを使う。使わないピークやニーが FP32 の範囲外でも処理できる。
            var output32 = (float)output;
            if (peak > output && (!float.IsFinite(output32) || output32 == 0))
            {
                return false;
            }

            // GPU で区間の両端が同じ値になる場合も、露出のみ、または上限クリップを選ぶ。
            var peak32 = (float)peak;
            var knee32 = (float)knee;
            if (peak <= output || peak32 == output32)
            {
                plan = new(0, 0, 0, scale32, 0, mix32, 0);
            }
            else if (knee32 >= output32)
            {
                plan = new(0, output32, 0, scale32, 0, mix32, 1);
            }
            else
            {
                // 区間が残る場合だけ、元の精度で無次元の係数を求める。
                if (!float.IsFinite(peak32) || kneeNits > 0 && knee32 == 0)
                {
                    return false;
                }

                var coefficient = (float)((peak - output) / (peak - knee));
                plan = new(peak32, output32, knee32, scale32, coefficient, mix32, 2);
            }

            error = null;
            return true;
        }

#if !YMM4_CST_STANDALONE && !YMM4_WRITER_STANDALONE
        /// <summary>以前受理した係数を、値 1 が 100 nit となる単位のまま復元します。</summary>
        public static MobiusToneMappingPlan Restore(float peak, float output, float knee, float scale,
            float coefficient, float channelMix, int mode)
        {
            if (mode is < 0 or > 3 || !float.IsFinite(peak) || peak < 0 || !float.IsFinite(output) || output < 0
                || !float.IsFinite(knee) || knee < 0 || !float.IsFinite(scale) || scale < 0
                || !float.IsFinite(coefficient) || coefficient is < 0 or > 1
                || !float.IsFinite(channelMix) || channelMix is < 0 or > 1
                || mode == 2 && (knee >= output || output >= peak || coefficient == 0))
            {
                throw new ArgumentException("cst-mobius-invalid-prepared-coefficients");
            }

            return new(peak, output, knee, scale, coefficient, channelMix, mode);
        }
#endif

        internal void ValidateMatrices(IReadOnlyList<float> output, IReadOnlyList<float> back)
        {
            if (!TryValidateMatrices(output, back, out var error))
            {
                throw new ArgumentException(error);
            }
        }

        internal bool TryValidateMatrices(IReadOnlyList<float> output, IReadOnlyList<float> back,
            [NotNullWhen(false)] out string? error)
        {
            static double Norm(IReadOnlyList<float> matrix) => Enumerable.Range(0, 3)
                .Max(row => Enumerable.Range(0, 3).Sum(column => Math.Abs((double)matrix[row * 3 + column])));
            var bound = 65504d * Scale;
            if (Mode != 0)
            {
                if (output.Count != 9 || back.Count != 9)
                {
                    error = "cst-mobius-invalid-matrix";
                    return false;
                }

                bound *= Norm(output) * Math.Max(1, Norm(back));
            }

            if (!double.IsFinite(bound) || bound * 1.00001 > float.MaxValue)
            {
                error = "cst-mobius-matrix-scale-outside-float32";
                return false;
            }

            error = null;
            return true;
        }
    }
}

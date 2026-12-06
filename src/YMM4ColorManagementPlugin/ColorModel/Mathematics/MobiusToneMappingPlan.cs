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
        {
            if (!double.IsFinite(outputNits) || outputNits < 0)
            {
                throw new ArgumentException("cst-rgb-clip-invalid-peak");
            }

            var output = (float)(outputNits / 100);
            if (!float.IsFinite(output) || outputNits > 0 && output <= 0)
            {
                throw new ArgumentException("cst-rgb-clip-peak-outside-float32");
            }

            return new(0, output, 0, 1, 0, 1, 3);
        }
        /// <summary>入力のピーク・倍率・出力のピークから、線形 RGB の変換を準備します。</summary>
        public static MobiusToneMappingPlan Create(double peakNits, double outputNits, double kneeNits,
            double scale, double channelMix)
        {
            if (!double.IsFinite(peakNits) || peakNits <= 0 || !double.IsFinite(outputNits) || outputNits < 0
                || !double.IsFinite(kneeNits) || kneeNits < 0 || !double.IsFinite(scale) || scale < 0
                || !double.IsFinite(channelMix) || channelMix < 0 || channelMix > 1)
            {
                throw new ArgumentException("cst-mobius-invalid-parameters");
            }
            // 出力ピーク 0 は、負値を含む全成分を黒へクリップする指定。
            if (outputNits == 0)
            {
                return CreateRgbClip(0);
            }

            var peak = scale * (peakNits / 100);
            var output = outputNits / 100;
            var knee = kneeNits / 100;
            if (!double.IsFinite(peak))
            {
                throw new ArgumentException("cst-mobius-scaled-peak-overflow");
            }
            // ニーより下の符号付き成分にも手動倍率が掛かるため、肩部とは別に FP32 の範囲を確認する。
            if (65504d * scale * 1.00001 > float.MaxValue)
            {
                throw new ArgumentException("cst-mobius-scale-outside-float32");
            }

            var mode = peak <= output ? 0 : knee >= output ? 1 : 2;
            // 区間の比だけで無次元の係数を求め、大きな区間同士の積を避ける。
            var coefficient = mode == 2 ? (peak - output) / (peak - knee) : 0;
            float F(double value)
            {
                var result = (float)value;
                if (!float.IsFinite(result) || (value != 0 && result == 0))
                {
                    throw new ArgumentException("cst-mobius-parameters-outside-float32");
                }

                return result;
            }
            // ピークとニーを使う圧縮経路だけ、それらの値を FP32 に換算する。
            var result = new MobiusToneMappingPlan(mode == 2 ? F(peak) : 0, mode != 0 ? F(output) : 0,
                mode == 2 ? F(knee) : 0, F(scale), F(coefficient), F(channelMix), mode);
            if (mode == 2 && (result.Knee >= result.Output || result.Output >= result.Peak || result.Coefficient <= 0))
            {
                throw new ArgumentException("cst-mobius-interval-outside-float32");
            }

            return result;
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
            static double Norm(IReadOnlyList<float> matrix) => Enumerable.Range(0, 3)
                .Max(row => Enumerable.Range(0, 3).Sum(column => Math.Abs((double)matrix[row * 3 + column])));
            var bound = 65504d * Scale;
            if (Mode != 0)
            {
                bound *= Norm(output) * Math.Max(1, Norm(back));
            }

            if (!double.IsFinite(bound) || bound * 1.00001 > float.MaxValue)
            {
                throw new ArgumentException("cst-mobius-matrix-scale-outside-float32");
            }
        }
    }
}

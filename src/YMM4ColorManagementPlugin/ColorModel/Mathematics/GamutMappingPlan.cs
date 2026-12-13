using System.Numerics;

#if YMM4_CST_STANDALONE
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing
#elif YMM4_WRITER_STANDALONE
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.ColorTransform
#else
namespace YMM4ColorManagementPlugin.ColorModel.Mathematics
#endif
{

    /// <summary>出力原色の輝度係数と、色域のクリップまたは圧縮に使う境界を保持します。</summary>
    internal sealed record GamutMappingPlan
    {
        private readonly float[]? outputMatrix, canonicalMatrix;

        internal GamutMappingPlan(int mode, float start, float peak, Vector3 weights,
            float[]? outputMatrix = null, float[]? canonicalMatrix = null)
        {
            Mode = mode;
            Start = start;
            Peak = peak;
            Weights = weights;
            this.outputMatrix = outputMatrix;
            this.canonicalMatrix = canonicalMatrix;
        }

        public int Mode
        {
            get;
        }
        public float Start
        {
            get;
        }
        public float Peak
        {
            get;
        }
        public Vector3 Weights
        {
            get;
        }

        /// <summary>変換先の行列に対応する線形 RGB 色域計画を作ります。ピークの値 1 は 100 nit です。</summary>
        public static GamutMappingPlan Create(int mode, double startPercent, float peak,
            IReadOnlyList<float> toOutput, IReadOnlyList<float> toCanonical)
        {
            ArgumentNullException.ThrowIfNull(toOutput);
            ArgumentNullException.ThrowIfNull(toCanonical);
            if (TryCreate(mode, startPercent, peak, toOutput, toCanonical, out var plan, out var error))
            {
                return plan!;
            }

            throw error == "cst-gamut-invalid-parameters" ? new ArgumentException(error) : new NotSupportedException(error);
        }

        internal static bool TryCreate(int mode, double startPercent, float peak,
            IReadOnlyList<float> toOutput, IReadOnlyList<float> toCanonical, out GamutMappingPlan? plan, out string? error)
        {
            plan = null;
            error = null;
            if (mode is not (1 or 2) || !double.IsFinite(startPercent) || startPercent < 0 || startPercent > 99
                || !float.IsFinite(peak) || peak < 0 || toOutput.Count != 9 || toCanonical.Count != 9)
            {
                error = "cst-gamut-invalid-parameters";
                return false;
            }

            var frozenOutput = toOutput.ToArray();
            var frozenCanonical = toCanonical.ToArray();
            foreach (var matrix in new[] { frozenOutput, frozenCanonical })
            {
                var norm = Enumerable.Range(0, 3).Max(r => Enumerable.Range(0, 3).Sum(c => Math.Abs((double)matrix[r * 3 + c])));
                // FP16 の乗算済み入力からアルファを外した RGB について、行列適用時の数値範囲を制限する。
                if (!double.IsFinite(norm) || norm > 1e12)
                {
                    error = "cst-gamut-matrix-outside-supported-range";
                    return false;
                }
            }

            // 成分ごとのクリップには輝度が不要。ソフト圧縮だけが正の輝度係数を必要とする。
            if (mode == 1)
            {
                plan = new(mode, (float)(startPercent / 100), peak, Vector3.Zero, frozenOutput, frozenCanonical);
                return true;
            }

            // 出力 RGB→基準 BT.2020 と、その XYZ の Y 成分を合成して、出力 RGB の輝度係数を得る。
            double[] y = [0.2627002120112671, 0.6779980715188708, 0.0593017164698620];
            var w = Enumerable.Range(0, 3).Select(c => Enumerable.Range(0, 3).Sum(r => y[r] * frozenCanonical[r * 3 + c])).ToArray();
            if (w.Any(v => !double.IsFinite(v) || v <= 0))
            {
                error = "cst-gamut-nonpositive-luminance-weights";
                return false;
            }

            var sum = w.Sum();
            plan = new(mode, (float)(startPercent / 100), peak, new((float)(w[0] / sum), (float)(w[1] / sum), (float)(w[2] / sum)),
                frozenOutput, frozenCanonical);
            return true;
        }

        internal bool MatchesMatrices(IReadOnlyList<float> toOutput, IReadOnlyList<float> toCanonical)
            => Same(outputMatrix, toOutput) && Same(canonicalMatrix, toCanonical);

        private static bool Same(float[]? expected, IReadOnlyList<float> actual)
        {
            if (expected is null || expected.Length != actual.Count)
            {
                return false;
            }

            for (var index = 0; index < expected.Length; index++)
            {
                if (BitConverter.SingleToInt32Bits(expected[index]) != BitConverter.SingleToInt32Bits(actual[index]))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>アルファを外した出力原色の線形 RGB を、値 1 が 100 nit の単位で受け取ります。Peak が 0 の場合は上限なしです。</summary>
        internal Vector3 Map(Vector3 rgb)
        {
            if (Mode == 1)
            {
                return Peak > 0 ? Vector3.Clamp(rgb, Vector3.Zero, new(Peak)) : Vector3.Max(rgb, Vector3.Zero);
            }

            var y = Vector3.Dot(rgb, Weights);
            // 無彩色軸の範囲外では同じ輝度の解が存在しないため、入力をそのまま返す。
            if (y < 0 || Peak > 0 && y > Peak)
            {
                return rgb;
            }

            if (y == 0 || Peak > 0 && y == Peak)
            {
                return new(y);
            }

            var d = rgb - new Vector3(y);
            var r = 0f;
            for (var i = 0; i < 3; i++)
            {
                if (d[i] < 0)
                {
                    r = Math.Max(r, -d[i] / y);
                }
                else if (Peak > 0)
                {
                    r = Math.Max(r, d[i] / (Peak - y));
                }
            }
            if (r <= Start)
            {
                return rgb;
            }

            var f = Start + (1 - Start) * (1 - MathF.Exp(-(r - Start) / (1 - Start)));
            return new Vector3(y) + d * (f / r);
        }
    }
}

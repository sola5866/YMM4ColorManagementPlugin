#if YMM4_IMAGE_INPUT
using YMM4ColorManagementPlugin.FileSource.WIC.Planning.Mathematics;
#else
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
#endif
#if YMM4_IMAGE_INPUT
namespace YMM4ColorManagementPlugin.FileSource.WIC.Planning.Icc
#else
namespace YMM4ColorManagementPlugin.ColorModel.Icc
#endif
{

    internal enum SdrRgbToneCurveKind
    {
        Identity, Gamma, Table, Parametric, Srgb
    }

    /// <summary>ICC の検証済みの係数やサンプルを不変の値として保持し、CPU の評価と GPU の準備で同じデータを使えるようにします。</summary>
    internal sealed class SdrRgbToneCurve
    {
        internal SdrRgbToneCurveKind Kind
        {
            get;
        }
        internal int ParametricKind
        {
            get;
        }
        internal IReadOnlyList<double> Parameters
        {
            get;
        }
        internal IReadOnlyList<double> Samples
        {
            get;
        }

        private SdrRgbToneCurve(SdrRgbToneCurveKind kind, int parametricKind = 0,
            double[]? parameters = null, double[]? samples = null)
        {
            Kind = kind;
            ParametricKind = parametricKind;
            Parameters = Array.AsReadOnly(parameters is null ? [] : (double[])parameters.Clone());
            Samples = Array.AsReadOnly(samples is null ? [] : (double[])samples.Clone());
        }

        internal static SdrRgbToneCurve Identity() => new(SdrRgbToneCurveKind.Identity);
        internal static SdrRgbToneCurve Gamma(double gamma) => new(SdrRgbToneCurveKind.Gamma, parameters: [gamma]);
        internal static SdrRgbToneCurve Table(double[] samples) => new(SdrRgbToneCurveKind.Table, samples: samples);
        internal static SdrRgbToneCurve Parametric(int kind, double[] parameters) => new(SdrRgbToneCurveKind.Parametric, kind, parameters);
        internal static SdrRgbToneCurve Srgb() => new(SdrRgbToneCurveKind.Srgb);

        // 整数画像の符号値は 0～1 に正規化して渡す。符号付きの値は TRC の後の行列変換で生じる。
        internal double Evaluate(double x)
        {
            var p = Parameters;
            switch (Kind)
            {
                case SdrRgbToneCurveKind.Identity:
                    return x;
                case SdrRgbToneCurveKind.Gamma:
                    return Math.Pow(x, p[0]);
                case SdrRgbToneCurveKind.Srgb:
                    return x <= .04045 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4);
                case SdrRgbToneCurveKind.Table:
                    var t = x * (Samples.Count - 1);
                    // x が 1 のときも最後の二点を使い、補間の右端を返せるようにする。
                    var index = Math.Min((int)t, Samples.Count - 2);
                    return Samples[index] + (Samples[index + 1] - Samples[index]) * (t - index);
                default:
                    return ParametricKind switch
                    {
                        0 => Math.Pow(x, p[0]),
                        1 => x >= -p[2] / p[1] ? Math.Pow(p[1] * x + p[2], p[0]) : 0,
                        2 => x >= -p[2] / p[1] ? Math.Pow(p[1] * x + p[2], p[0]) + p[3] : p[3],
                        3 => x >= p[4] ? Math.Pow(p[1] * x + p[2], p[0]) : p[3] * x,
                        4 => x >= p[4] ? Math.Pow(p[1] * x + p[2], p[0]) + p[5] : p[3] * x + p[6],
                        _ => throw new InvalidOperationException("icc-parametric-kind")
                    };
            }
        }
    }
}

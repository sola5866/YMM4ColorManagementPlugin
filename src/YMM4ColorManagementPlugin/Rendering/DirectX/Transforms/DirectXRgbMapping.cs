using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    /// <summary>ストレートアルファの線形 RGB を処理します。ピークと膝位置の単位は nit です。</summary>
    internal sealed class RgbToneMapping
    {
        internal MobiusToneMappingPlan Plan
        {
            get;
        }

        private RgbToneMapping(MobiusToneMappingPlan plan) => Plan = plan;

        /// <summary>倍率を適用してから Möbius の肩部で圧縮します。チャンネル混合は RGB 比を保つ 0 から、成分別に処理する 1 までです。</summary>
        public static RgbToneMapping Mobius(double inputPeakNits, double outputPeakNits, double kneeNits,
            double scale, double channelMix)
            => new(MobiusToneMappingPlan.Create(inputPeakNits, outputPeakNits, kneeNits, scale, channelMix));

        /// <summary>各成分を 0 から指定したピークまでに制限します。ピークが 0 の場合は黒になります。</summary>
        public static RgbToneMapping ClipRgb(double outputPeakNits) => new(MobiusToneMappingPlan.CreateRgbClip(outputPeakNits));
    }

    internal enum RgbGamutMappingMode
    {
        None = 0,
        Clip = 1,
        Compress = 2,
    }

    /// <summary>線形 RGB のマッピングに使う出力原色の係数です。出力伝達関数を適用する前に使います。</summary>
    internal sealed class DirectXRgbMapping
    {
        private readonly ColorEncodingPlan output;
        private readonly object preparationGate = new();
        private RgbMappingShaderSource.PreparedMapping? prepared;
        internal MobiusToneMappingPlan? Tone
        {
            get;
        }
        internal GamutMappingPlan? Gamut
        {
            get;
        }
        internal PqIndexedRgbToneMapping? Lut
        {
            get;
        }

        /// <summary>トーン処理に続いて色域をマッピングします。色域ピークを省略すると、上限は開いたままになります。</summary>
        public static DirectXRgbMapping Create(ColorEncodingPlan output, RgbToneMapping? tone = null,
            RgbGamutMappingMode gamut = RgbGamutMappingMode.None, double compressionStartPercent = 80,
            double? gamutPeakNits = null)
            => Create(output, tone, gamut, compressionStartPercent, gamutPeakNits, null);

        /// <summary>PQ を添字に使う LUT と任意の色域マッピングを準備します。どちらも出力伝達関数を適用する前に実行します。</summary>
        public static DirectXRgbMapping CreateWithPqLut(ColorEncodingPlan output, PqIndexedRgbToneMapping lut,
            RgbGamutMappingMode gamut = RgbGamutMappingMode.None, double compressionStartPercent = 80,
            double? gamutPeakNits = null)
        {
            ArgumentNullException.ThrowIfNull(lut);
            return Create(output, null, gamut, compressionStartPercent, gamutPeakNits, lut);
        }

        private static DirectXRgbMapping Create(ColorEncodingPlan output, RgbToneMapping? tone, RgbGamutMappingMode gamut,
            double compressionStartPercent, double? gamutPeakNits, PqIndexedRgbToneMapping? lut)
        {
            ArgumentNullException.ThrowIfNull(output);
            if (tone is null && lut is null && gamut == RgbGamutMappingMode.None)
            {
                throw new ArgumentException("Select at least one RGB mapping.");
            }

            var peak = (float)(gamutPeakNits.GetValueOrDefault() / 100);
            if (gamutPeakNits.HasValue && (!float.IsFinite(peak) || peak <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(gamutPeakNits));
            }

            var gamutPlan = gamut == RgbGamutMappingMode.None ? null : GamutMappingPlan.Create((int)gamut,
                compressionStartPercent, peak, output.CanonicalToRgb.Values, output.RgbToCanonical.Values);
            return new(output, tone?.Plan, gamutPlan, lut);
        }

        /// <summary>受理済みの数値係数を DirectX の RGB 変換へ渡します。</summary>
        public static DirectXRgbMapping FromPrepared(ColorEncodingPlan output, MobiusToneMappingPlan? tone,
            GamutMappingPlan? gamut, PqIndexedRgbToneMapping? lut = null)
        {
            ArgumentNullException.ThrowIfNull(output);
            if ((tone is null && gamut is null && lut is null) || (tone is not null && lut is not null))
            {
                throw new ArgumentException("Choose compatible RGB mappings.");
            }

            RequireGamutPrimaries(output, gamut);
            return new(output, tone, gamut, lut);
        }

        internal static void RequireGamutPrimaries(ColorEncodingPlan output, GamutMappingPlan? gamut)
        {
            if (gamut is not null && !gamut.MatchesMatrices(output.CanonicalToRgb.Values, output.RgbToCanonical.Values))
            {
                throw new ArgumentException("The prepared gamut mapping uses different output primaries.", nameof(gamut));
            }
        }

        internal DirectXRgbMapping(ColorEncodingPlan output, MobiusToneMappingPlan? tone, GamutMappingPlan? gamut,
            PqIndexedRgbToneMapping? lut = null)
        {
            tone?.ValidateMatrices(output.CanonicalToRgb.Values, output.RgbToCanonical.Values);
            this.output = output;
            Tone = tone;
            Gamut = gamut;
            Lut = lut;
        }

        internal void RequireOutputPrimaries(ColorEncodingPlan actual)
        {
            if (!SamePrimaries(actual))
            {
                throw new ArgumentException("RGB mapping was prepared for different output primaries.");
            }
        }

        internal bool Matches(ColorEncodingPlan actual, MobiusToneMappingPlan? tone, GamutMappingPlan? gamut, PqIndexedRgbToneMapping? lut)
            => Lut == lut && RgbMappingShaderSource.PreparedMapping.SameTone(Tone, tone)
                && RgbMappingShaderSource.PreparedMapping.SameGamut(Gamut, gamut) && SamePrimaries(actual);

        internal RgbMappingShaderSource.PreparedMapping PrepareShaderSource(
            RgbMappingShaderSource.PreparedMapping? equivalent, out bool created)
        {
            // 通常変換と点演算の事前計画で同じHLSLを使う。GPU資源と更新は保持しない。
            lock (preparationGate)
            {
                created = prepared is null && equivalent is null;
                return prepared ??= equivalent ?? new(Tone, Gamut, output, Lut);
            }
        }

        private bool SamePrimaries(ColorEncodingPlan actual)
            => ReferenceEquals(output, actual) || SameMatrix(output.CanonicalToRgb, actual.CanonicalToRgb)
                && SameMatrix(output.RgbToCanonical, actual.RgbToCanonical);

        private static bool SameMatrix(Matrix3x3Values expected, Matrix3x3Values actual)
        {
            if (ReferenceEquals(expected, actual))
            {
                return true;
            }

            for (var i = 0; i < expected.Values.Count; i++)
            {
                if (BitConverter.SingleToInt32Bits(expected.Values[i]) != BitConverter.SingleToInt32Bits(actual.Values[i]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>処理器で直前に使用した RGB 計画を再利用します。画素や GPU 資源は保持しません。</summary>
    internal sealed class DirectXRgbMappingPreparation
    {
        private readonly GpuEncodingProgramCache cache = new();

        public DirectXRgbMapping Prepare(ColorEncodingPlan output, MobiusToneMappingPlan? tone,
            GamutMappingPlan? gamut, PqIndexedRgbToneMapping? lut = null)
        {
            ArgumentNullException.ThrowIfNull(output);
            if ((tone is null && gamut is null && lut is null) || (tone is not null && lut is not null))
            {
                throw new ArgumentException("Choose compatible RGB mappings.");
            }

            DirectXRgbMapping.RequireGamutPrimaries(output, gamut);
            return cache.SelectMapping(output, tone, gamut, lut);
        }
    }
}

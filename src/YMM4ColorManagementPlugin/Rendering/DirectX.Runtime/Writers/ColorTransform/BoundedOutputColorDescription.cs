namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers.ColorTransform
{

    /// <summary>確定した配信用の色処理方針です。エンコーダー、画素のパッキング、ファイル形式は別に決めます。
    /// 共通の入力は 1 単位あたり 100 nit のアルファ乗算済み Canonical RGB です。出力は不透明な符号化済み RGB です。</summary>
    internal sealed class BoundedOutputColorDescription
    {
        public string Profile
        {
            get;
        }
        public double White
        {
            get;
        }
        public double Peak
        {
            get;
        }
        public double Knee => Mapping.Automatic ? Peak * .5 : Mapping.KneeNits;
        public OutputMappingRequest Mapping
        {
            get;
        }
        public double HlgGamma
        {
            get;
        }
        public string Tone => Mapping.Tone;
        public string Gamut => Mapping.Gamut;

        public BoundedOutputColorDescription(string profile, double white, double? peak,
            OutputMappingRequest mapping)
        {
            if (profile is not "sdr-bt709" and not "sdr-bt2020" and not "srgb" and not "hdr-bt2100-pq" and not "hdr-bt2100-hlg")
            {
                throw new ArgumentException("Unsupported delivery color space.", nameof(profile));
            }

            if (!double.IsFinite(white) || white <= 0 || white > 10000)
            {
                throw new ArgumentOutOfRangeException(nameof(white));
            }

            Profile = profile;
            White = white;
            var hdr = profile.StartsWith("hdr-", StringComparison.Ordinal);
            Peak = hdr ? peak ?? double.NaN : white;
            if (hdr && (!double.IsFinite(Peak) || Peak <= 0 || Peak > 10000))
            {
                throw new ArgumentOutOfRangeException(nameof(peak));
            }

            ArgumentNullException.ThrowIfNull(mapping);
            mapping.Validate();
            // この変更不可の要求を作る前に、使用していない手動値の履歴を Writer が除く。
            Mapping = mapping;
            HlgGamma = profile == "hdr-bt2100-hlg" ? 1.2 : 1;
        }
    }
}

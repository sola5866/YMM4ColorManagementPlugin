namespace YMM4ColorManagementPlugin.PluginApi
{
    /// <summary>入力の配置と色域処理で、その呼出しだけに使う輝度条件です。</summary>
    public readonly record struct ColorConversionConditions
    {
        public ColorConversionConditions(double? SdrWhiteNits = null, double? GamutPeakNits = null)
        {
            if (SdrWhiteNits is { } white && (!double.IsFinite(white) || white <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(SdrWhiteNits));
            }

            if (GamutPeakNits is { } peak && (!double.IsFinite(peak) || peak < 0))
            {
                throw new ArgumentOutOfRangeException(nameof(GamutPeakNits));
            }

            this.SdrWhiteNits = SdrWhiteNits;
            this.GamutPeakNits = GamutPeakNits is 0 ? 0 : GamutPeakNits;
        }

        public double? SdrWhiteNits { get; }
        public double? GamutPeakNits { get; }
    }
}

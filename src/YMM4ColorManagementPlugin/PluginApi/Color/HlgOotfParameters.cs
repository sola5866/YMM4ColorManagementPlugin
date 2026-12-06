namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>RGB の符号を扱う OOTF の係数です。輝度の計算は dot(weights, abs(scene RGB)) を使います。</summary>
    internal sealed class HlgOotfParameters
    {
        public HlgOotfParameters(float peakNits, float systemGamma, float redLuma, float greenLuma, float blueLuma)
        {
            if (!Positive(peakNits) || !Positive(systemGamma) || !Positive(redLuma) || !Positive(greenLuma) || !Positive(blueLuma)
                || Math.Abs((double)redLuma + greenLuma + blueLuma - 1) > 1e-5)
            {
                throw new ArgumentException("color-hlg-ootf-parameters-invalid");
            }

            PeakNits = peakNits;
            SystemGamma = systemGamma;
            RedLuma = redLuma;
            GreenLuma = greenLuma;
            BlueLuma = blueLuma;
        }
        public float PeakNits
        {
            get;
        }
        public float SystemGamma
        {
            get;
        }
        public float RedLuma
        {
            get;
        }
        public float GreenLuma
        {
            get;
        }
        public float BlueLuma
        {
            get;
        }
        private static bool Positive(float value) => float.IsFinite(value) && value > 0;
    }
}

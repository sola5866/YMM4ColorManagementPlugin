namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Arguments.Backends
{
    internal static class AmfEncoderArguments
    {
        internal static void Apply(WriterConfiguration configuration, Action<string, string> setOption)
        {
            string mode = EncoderControl.Mode(configuration);
            setOption("quality", EncoderControl.Speed(configuration));
            setOption("rc", mode == "vbr" ? "vbr_peak" : mode);
            // CQP では各フレーム種別の量子化値を揃える。-qp_b は出力コーデックに応じて追加する。
            if (mode == "cqp")
            {
                if (configuration.Crf != Math.Truncate(configuration.Crf))
                {
                    throw new FormatException("AMF QP must be an integer from 0 to 51.");
                }

                string quality = configuration.Crf.ToString(System.Globalization.CultureInfo.InvariantCulture);
                setOption("qp_i", quality);
                setOption("qp_p", quality);
                if (configuration.Codec is "libx264" or "av1")
                {
                    setOption("qp_b", quality);
                }
            }
        }
    }
}

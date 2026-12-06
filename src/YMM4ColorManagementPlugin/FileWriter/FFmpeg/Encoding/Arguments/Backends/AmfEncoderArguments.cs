namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Arguments.Backends
{
    internal static class AmfEncoderArguments
    {
        internal static void Append(List<string> arguments, WriterConfiguration configuration, string quality, string bitrate, bool hevc)
        {
            string mode = EncoderControl.Mode(configuration);
            arguments.AddRange(["-quality", EncoderControl.Speed(configuration), "-rc", mode == "vbr" ? "vbr_peak" : mode]);
            // CQP では各フレーム種別の量子化値を揃える。-qp_b は出力コーデックに応じて追加する。
            if (mode == "cqp")
            {
                if (configuration.Crf != Math.Truncate(configuration.Crf))
                {
                    throw new FormatException("AMF QP must be an integer from 0 to 51.");
                }

                arguments.AddRange(["-qp_i", quality, "-qp_p", quality]);
                if (configuration.Codec is "libx264" or "av1")
                {
                    arguments.AddRange(["-qp_b", quality]);
                }
            }
        }
    }
}

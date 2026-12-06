namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Arguments.Backends
{
    internal static class QsvEncoderArguments
    {
        internal static void Append(List<string> arguments, WriterConfiguration configuration, string quality, string bitrate)
        {
            arguments.AddRange(["-preset", EncoderControl.Speed(configuration)]);
            // ビットレート制御を使わない場合だけ QSV の品質値を指定する。指定できるのは 1〜51 の整数。
            if (!EncoderControl.IsBitrate(configuration) && (configuration.Crf < 1 || configuration.Crf != Math.Truncate(configuration.Crf)))
            {
                throw new FormatException("QSV quality must be an integer from 1 to 51.");
            }

            if (!EncoderControl.IsBitrate(configuration))
            {
                arguments.AddRange(["-global_quality", quality]);
            }
        }
    }
}

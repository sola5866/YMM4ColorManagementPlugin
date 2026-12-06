namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Arguments.Backends
{
    internal static class NvencEncoderArguments
    {
        internal static void Append(List<string> arguments, WriterConfiguration configuration, string quality, string bitrate)
        {
            string mode = EncoderControl.Mode(configuration);
            arguments.AddRange(["-preset", EncoderControl.Speed(configuration), "-rc", mode == "cbr" ? "cbr" : "vbr"]);
            // CQ ではビットレート指定を 0 にし、ゼロが自動扱いになる -cq には正の値を要求する。
            if (mode == "cq")
            {
                if (configuration.Crf <= 0)
                {
                    throw new FormatException("NVENC CQ must be greater than zero (zero means automatic).");
                }

                arguments.AddRange(["-b:v", "0", "-cq", quality]);
            }
        }
    }
}

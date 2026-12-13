namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Arguments.Backends
{
    internal static class SoftwareEncoderArguments
    {
        internal static void Append(List<string> arguments, WriterConfiguration configuration, string quality, string bitrate)
        {
            // ソフトウェアエンコーダーごとに、速度と品質の選択を対応する FFmpeg 引数へ写す。
            if (EncoderControl.IsAom(configuration))
            {
                arguments.AddRange(["-usage", "good", "-cpu-used", EncoderControl.Speed(configuration), "-row-mt", "1"]);
                arguments.AddRange(EncoderControl.IsBitrate(configuration) ? ["-b:v", bitrate] : ["-crf", quality, "-b:v", "0"]);
            }
            else if (configuration.Codec == "av1")
            {
                bool explicitZero = !EncoderControl.IsBitrate(configuration) && configuration.Crf == 0;
                string parameters = explicitZero ? "pred-struct=2:crf=0" : "pred-struct=2";
                if (configuration.Metadata.IsSet)
                {
                    parameters += ":" + Av1MetadataObuWriter.SvtParameters(configuration.Metadata);
                }

                arguments.AddRange(["-preset", EncoderControl.Speed(configuration), "-svtav1-params", parameters]);
                if (EncoderControl.IsBitrate(configuration))
                {
                    arguments.AddRange(["-b:v", bitrate]);
                }
                else if (!explicitZero)
                {
                    arguments.AddRange(["-crf", quality]);
                }
            }
            else if (configuration.Codec == "vp9")
            {
                // 行単位の並列化を有効にし、タイル列数は解像度に応じて libvpx に選ばせる。
                arguments.AddRange(["-deadline", "good", "-cpu-used", EncoderControl.Speed(configuration), "-row-mt", "1"]);
                arguments.AddRange(EncoderControl.IsBitrate(configuration) ? ["-b:v", bitrate] : ["-crf", quality, "-b:v", "0"]);
            }
            else
            {
                arguments.AddRange(["-preset", EncoderControl.Speed(configuration), EncoderControl.IsBitrate(configuration) ? "-b:v" : "-crf", EncoderControl.IsBitrate(configuration) ? bitrate : quality]);
            }
        }
    }
}

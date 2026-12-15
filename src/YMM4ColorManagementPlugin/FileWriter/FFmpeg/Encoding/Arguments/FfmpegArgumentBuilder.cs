using System.Globalization;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Arguments
{
    internal static class FfmpegArgumentBuilder
    {
        internal static IReadOnlyList<string> Video(ResolvedEncodingPlan plan, string output)
        {
            var c = plan.Configuration;
            bool hevc = plan.IsHevc;
            string primaries = plan.DeliveryPrimaries, transfer = plan.DeliveryTransfer;
            var values = EncoderOptions.Parse(c.VideoOptions, OptionStream.Video, hevc).Values;
            // 追加引数に画面が管理する項目があれば、値が一致していても重複として拒否する。
            if (values.ContainsKey("preset") || values.ContainsKey("crf") || values.ContainsKey("b:v"))
            {
                throw new FormatException("Additional options must not override the selected speed or quality settings.");
            }

            string quality = c.Crf.ToString(CultureInfo.InvariantCulture), bitrate = c.VideoBitrate.ToString(CultureInfo.InvariantCulture);
            var args = new List<string>{"-hide_banner","-loglevel","warning","-nostdin","-n","-f","rawvideo","-pixel_format",plan.InputPixelFormat,
                "-video_size",$"{plan.Layout.Width}x{plan.Layout.Height}","-framerate",plan.OutputRate.ToString(),
                "-color_range",plan.ColorRange,"-colorspace",plan.ColorMatrix,
                "-color_primaries",primaries,"-color_trc",transfer,"-i","pipe:0","-map","0:v:0","-an","-c:v",plan.Encoder};
            switch (plan.Descriptor.Arguments)
            {
                case EncoderArgumentKind.Software:
                    SoftwareEncoderArguments.Append(args, c, quality, bitrate);
                    break;
                case EncoderArgumentKind.Nvenc:
                    NvencEncoderArguments.Append(args, c, quality, bitrate);
                    break;
                case EncoderArgumentKind.Qsv:
                    QsvEncoderArguments.Append(args, c, quality, bitrate);
                    break;
                case EncoderArgumentKind.Amf:
                    AmfEncoderArguments.Apply(c, (name, value) => args.AddRange(["-" + name, value]));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(plan.Descriptor.Arguments));
            }

            string mode = EncoderControl.Mode(c);
            if (mode is "vbr" or "cbr")
            {
                args.AddRange(["-b:v", bitrate, "-maxrate", (mode == "cbr" ? c.VideoBitrate : c.MaximumVideoBitrate).ToString(CultureInfo.InvariantCulture), "-bufsize", (c.VbvBufferBits ?? c.VideoBitrate * 2).ToString(CultureInfo.InvariantCulture)]);
            }

            if (c.GopFrames is { } gop)
            {
                args.AddRange(["-g", gop.ToString(CultureInfo.InvariantCulture)]);
            }

            if (c.BFrames is { } bf)
            {
                args.AddRange(["-bf", bf.ToString(CultureInfo.InvariantCulture)]);
            }

            args.AddRange(["-pix_fmt","+"+plan.OutputPixelFormat,"-profile:v",plan.FfmpegProfile,
                "-color_primaries",primaries,"-color_trc",transfer,"-colorspace",plan.ColorMatrix,"-color_range",plan.ColorRange]);
            if (plan.Layout.PixelFormat == "yuv420")
            {
                args.AddRange(["-chroma_sample_location", plan.Layout.ChromaLocation]);
            }

            if (plan.Finalization.EncodeFilter is { } filter)
            {
                args.AddRange(["-bsf:v", filter]);
            }

            if (!plan.IsHardware && !plan.Codec.IsModern)
            {
                string matrix = plan.Layout.Matrix;
                string parameters = "range=" + (hevc ? plan.Layout.Range : plan.ColorRange) + ":colorprim=" + primaries + ":transfer=" + transfer + ":colormatrix=" + matrix;
                if (plan.Layout.PixelFormat == "yuv420")
                {
                    parameters = "chromaloc=0:" + parameters;
                }

                if (hevc)
                {
                    parameters += ":" + (plan.ColorSpace == "hdr-bt2100-pq" ? c.Metadata.EncodeX265(true) : "hdr10=0:cll=0");
                    if (values.TryGetValue("x265-params", out var extra))
                    {
                        parameters += ":" + extra;
                    }
                }
                else if (c.Metadata.IsSet)
                {
                    throw new FormatException("Manual HDR metadata requires HEVC software encoding.");
                }

                args.AddRange([hevc ? "-x265-params" : "-x264-params", parameters]);
            }

            var finalization = plan.Finalization;
            MuxArgumentBuilder.AppendMp4Options(args, plan.OutputRate, finalization.RequiresMux ? plan.Media.SampleRate : null,
                fastStart: finalization.FastStart == FastStartStage.Encode);
            args.AddRange(["-f", "mp4", output]);
            return args.AsReadOnly();
        }
    }
}

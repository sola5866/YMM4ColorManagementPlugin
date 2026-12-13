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
            if (c.EncodingMode == "software")
            {
                SoftwareEncoderArguments.Append(args, c, quality, bitrate);
            }
            else if (plan.Encoder.EndsWith("_nvenc", StringComparison.Ordinal))
            {
                NvencEncoderArguments.Append(args, c, quality, bitrate);
            }
            else if (plan.Encoder.EndsWith("_qsv", StringComparison.Ordinal))
            {
                QsvEncoderArguments.Append(args, c, quality, bitrate);
            }
            else if (plan.Encoder.EndsWith("_amf", StringComparison.Ordinal))
            {
                AmfEncoderArguments.Append(args, c, quality, bitrate, hevc);
            }

            if (EncoderControl.Mode(c) is "vbr" or "cbr")
            {
                args.AddRange(["-b:v", bitrate, "-maxrate", (EncoderControl.Mode(c) == "cbr" ? c.VideoBitrate : c.MaximumVideoBitrate).ToString(CultureInfo.InvariantCulture), "-bufsize", (c.VbvBufferBits ?? c.VideoBitrate * 2).ToString(CultureInfo.InvariantCulture)]);
            }

            if (c.GopFrames is { } gop)
            {
                args.AddRange(["-g", gop.ToString(CultureInfo.InvariantCulture)]);
            }

            if (c.BFrames is { } bf)
            {
                args.AddRange(["-bf", bf.ToString(CultureInfo.InvariantCulture)]);
            }

            string encoderProfile = plan.Encoder switch
            {
                "av1_nvenc" => "0",
                "vp9_qsv" => c.BitDepth == 10 ? "profile2" : "profile0",
                _ => plan.Profile
            };
            args.AddRange(["-pix_fmt","+"+plan.OutputPixelFormat,"-profile:v",encoderProfile,
                "-color_primaries",primaries,"-color_trc",transfer,"-colorspace",plan.ColorMatrix,"-color_range",plan.ColorRange]);
            if (plan.Layout.PixelFormat == "yuv420")
            {
                args.AddRange(["-chroma_sample_location", plan.Layout.ChromaLocation]);
            }

            if (BitstreamFilter(plan) is { } filter)
            {
                args.AddRange(["-bsf:v", filter]);
            }
            if (c.EncodingMode == "software" && !EncoderControl.Modern(c.Codec))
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
            var finalization = OutputFinalizationPlan.Create(c, plan.OutputTarget);
            MuxArgumentBuilder.AppendMp4Options(args, plan.OutputRate, finalization.RequiresMux ? plan.Media.SampleRate : null,
                fastStart: !finalization.RequiresMux && plan.OutputTarget.FastStartEnabled);
            args.AddRange(["-f", "mp4", output]);
            return args.AsReadOnly();
        }

        internal static string? BitstreamFilter(ResolvedEncodingPlan plan)
        {
            string codec = plan.Configuration.Codec;
            if (plan.IsHardware && plan.Layout.PixelFormat == "yuv420" && !EncoderControl.Modern(codec))
            {
                return (plan.IsHevc ? "hevc_metadata" : "h264_metadata") + "=chroma_sample_loc_type=0";
            }

            if (codec == "vp9")
            {
                return "vp9_metadata=color_space=" + (plan.DeliveryMatrix == "bt2020nc" ? "bt2020" : "bt709") + ":color_range=" + plan.ColorRange;
            }
            if (codec != "av1")
            {
                return null;
            }

            int primary = plan.DeliveryPrimaries == "bt2020" ? 9 : 1;
            int trc = plan.DeliveryTransfer switch
            {
                "smpte2084" => 16,
                "arib-std-b67" => 18,
                "iec61966-2-1" => 13,
                "bt2020-10" => 14,
                _ => 1
            };
            return $"av1_metadata=color_primaries={primary}:transfer_characteristics={trc}:matrix_coefficients={(plan.DeliveryMatrix == "bt2020nc" ? 9 : 1)}:color_range={plan.ColorRange}"
                + (plan.Layout.PixelFormat == "yuv420" ? ":chroma_sample_position=vertical" : "");
        }
    }
}

using System.Globalization;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans;
using static FFmpeg.AutoGen.ffmpeg;
using static YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native.NativeEncodingError;
using Device = Vortice.Direct3D11.ID3D11Device;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native
{
    internal sealed unsafe class NvencVideoEncoder : D3D11VideoEncoder
    {
        internal NvencVideoEncoder(Device device, ResolvedEncodingPlan plan, string outputPath, int surfaceLimit)
            : base(device, plan, outputPath, surfaceLimit, ConfigureNvenc)
        {
            try
            {
                long surfaces = 0, delay = 0;
                CheckCapability(av_opt_get_int(Encoder->priv_data, "surfaces", 0, &surfaces), "Concurrent surfaces");
                CheckCapability(av_opt_get_int(Encoder->priv_data, "delay", 0, &delay), "Output delay");
                // 自動設定された並行面数と最初の出力までの遅延は GPU とプリセットに依存する。
                if (surfaces <= 0 || surfaces > surfaceLimit || delay < 0 || delay >= surfaceLimit)
                {
                    throw new NotSupportedException($"NVENC surfaces={surfaces}, delay={delay}, reserved={surfaceLimit}.");
                }

                RequiredSurfaces = surfaces;
                Delay = delay;
            }
            catch (Exception primary)
            {
                Rollback(primary, Dispose);
                throw;
            }
        }

        internal long RequiredSurfaces { get; }
        internal long Delay { get; }

        private static void ConfigureNvenc(AVCodecContext* encoder, ResolvedEncodingPlan plan)
        {
            if (!NvencDirectInputPolicy.SupportsEncoder(plan.Descriptor))
            {
                throw new NotSupportedException(plan.Encoder);
            }

            var configuration = plan.Configuration;
            if (plan.IsHevc)
            {
                SetOption(encoder, "profile", plan.FfmpegProfile);
            }
            else
            {
                encoder->profile = int.Parse(plan.FfmpegProfile, CultureInfo.InvariantCulture);
            }
            if (configuration.BFrames is { } bf)
            {
                encoder->max_b_frames = bf;
            }
            if (configuration.GopFrames is { } gop)
            {
                encoder->gop_size = gop;
            }

            string mode = EncoderControl.Mode(configuration);
            SetOption(encoder, "preset", EncoderControl.Speed(configuration));
            SetOption(encoder, "rc", mode == "cbr" ? "cbr" : "vbr");
            if (mode == "cq")
            {
                encoder->bit_rate = 0;
                SetOption(encoder, "cq", configuration.Crf.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                encoder->bit_rate = configuration.VideoBitrate;
                encoder->rc_max_rate = mode == "cbr" ? configuration.VideoBitrate : configuration.MaximumVideoBitrate;
                encoder->rc_buffer_size = checked((int)(configuration.VbvBufferBits ?? configuration.VideoBitrate * 2));
            }
        }
    }
}

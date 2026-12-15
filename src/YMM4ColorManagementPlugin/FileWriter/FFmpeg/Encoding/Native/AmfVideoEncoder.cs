using FFmpeg.AutoGen;
using static FFmpeg.AutoGen.ffmpeg;
using Device = Vortice.Direct3D11.ID3D11Device;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native
{
    /// <summary>AMF が遅延出力まで保持する P010 面を、取消時にも回収します。</summary>
    internal sealed unsafe class AmfVideoEncoder : D3D11VideoEncoder
    {
        internal AmfVideoEncoder(Device device, ResolvedEncodingPlan plan, string outputPath, int surfaceLimit)
            : base(device, plan, outputPath, surfaceLimit, ConfigureAmf) { }

        private static void ConfigureAmf(AVCodecContext* encoder, ResolvedEncodingPlan plan)
        {
            var configuration = plan.Configuration;
            if (!AmfDirectInputPolicy.SupportsEncoder(plan.Descriptor) || !AmfDirectInputPolicy.SupportsControl(configuration))
            {
                throw new NotSupportedException(plan.Encoder);
            }

            SetOption(encoder, "profile", plan.FfmpegProfile);
            AmfEncoderArguments.Apply(configuration, (name, value) => SetOption(encoder, name, value));
            if (EncoderControl.Mode(configuration) == "vbr")
            {
                encoder->bit_rate = configuration.VideoBitrate;
                encoder->rc_max_rate = configuration.MaximumVideoBitrate;
                encoder->rc_buffer_size = checked((int)(configuration.VbvBufferBits ?? configuration.VideoBitrate * 2));
            }
        }

        protected override void ReturnInputs(bool needsDrain)
        {
            // 未送信の参照を先に外す。面自体は GPU 完了とエンコーダーの返却が判明するまで所有する。
            av_frame_unref(Frames.Input);
            if (needsDrain)
            {
                // ドライバー内部で停止しても、待機側から使用中の codec や面を解放しない。
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var token = deadline.Token;
                Task? recovery = null;
                try
                {
                    recovery = Task.Run(() => DiscardPackets(token), token);
                    recovery.WaitAsync(token).GetAwaiter().GetResult();
                }
                catch (Exception error)
                {
                    if (recovery is { IsCompleted: false } || AvailableSurfaces != SurfaceCount)
                    {
                        throw new NativeSurfacesInUseException("AMF input recovery failed. Retaining the encoder and P010 surfaces.", error);
                    }
                    throw new IOException("AMF discard drain failed.", error);
                }
            }

            VerifyReturnedInputs();
        }

        protected override void VerifyReturnedInputs()
        {
            if (AvailableSurfaces != SurfaceCount)
            {
                throw new NativeSurfacesInUseException("AMF did not return all P010 surfaces.");
            }
        }
    }
}

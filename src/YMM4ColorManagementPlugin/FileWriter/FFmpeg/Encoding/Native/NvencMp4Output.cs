using System.Globalization;
using System.IO;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Arguments;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans;
using static FFmpeg.AutoGen.ffmpeg;
using static YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native.NativeEncodingError;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native
{
    /// <summary>色タグとクロマ位置を補正した映像を一時 MP4 に格納します。静的 HDR 追記は既存の確定処理に委ねます。</summary>
    internal sealed unsafe class NvencMp4Output : IDisposable
    {
        private AVFormatContext* file;
        private AVBSFContext* filter;
        private AVPacket* filtered;
        private long lastDts = long.MinValue;
        private readonly HashSet<long> outstanding = [];

        internal long PacketsWritten { get; private set; }

        internal NvencMp4Output(ResolvedEncodingPlan plan, AVCodecContext* encoder, string path, bool fastStart)
        {
            try
            {
                string description = FfmpegArgumentBuilder.BitstreamFilter(plan)
                    ?? throw new NotSupportedException("A bitstream metadata filter is required.");
                AVBSFContext* bsf = null;
                CheckCapability(av_bsf_list_parse_str(description, &bsf), "Metadata filter");
                filter = bsf;
                filter->time_base_in = encoder->time_base;
                CheckCapability(avcodec_parameters_from_context(filter->par_in, encoder), "Encoder parameters");
                CheckCapability(av_bsf_init(filter), "Metadata filter initialization");
                filtered = av_packet_alloc();
                if (filtered == null)
                {
                    throw new OutOfMemoryException();
                }

                AVFormatContext* context = null;
                CheckCapability(avformat_alloc_output_context2(&context, null, "mp4", path), "MP4 context");
                file = context;
                var video = avformat_new_stream(file, null);
                if (video == null)
                {
                    throw new OutOfMemoryException();
                }

                video->time_base = encoder->time_base;
                video->avg_frame_rate = encoder->framerate;
                CheckCapability(avcodec_parameters_copy(video->codecpar, filter->par_out), "MP4 stream parameters");

                bool mux = OutputFinalizationPlan.Create(plan.Configuration, plan.OutputTarget).RequiresMux;
                SetOption("video_track_timescale", plan.OutputRate.Numerator.ToString(CultureInfo.InvariantCulture));
                SetOption("movie_timescale", (mux ? plan.Media.SampleRate : 48000).ToString(CultureInfo.InvariantCulture));
                SetOption("movflags", fastStart && !mux ? "+write_colr+faststart" : "+write_colr");

                AVIOContext* io = null;
                Check(avio_open(&io, path, AVIO_FLAG_WRITE), "Open temporary MP4");
                file->pb = io;
                Check(avformat_write_header(file, null), "MP4 header");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void SetOption(string name, string value)
            => CheckCapability(av_opt_set(file->priv_data, name, value, 0), name);

        internal void Accept(long pts) => outstanding.Add(pts);

        internal void Write(AVPacket* packet, CancellationToken token)
        {
            // EAGAIN のときは入力の所有権が移らない。出力用には別の AVPacket を使う。
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int result = av_bsf_send_packet(filter, packet);
                if (result != AVERROR(EAGAIN))
                {
                    Check(result, "Send metadata filter packet");
                    break;
                }
                if (!Drain(flush: false, token))
                {
                    throw new InvalidDataException("The metadata filter cannot accept input or produce output.");
                }
            }
            Drain(flush: packet == null, token);
        }

        private bool Drain(bool flush, CancellationToken token)
        {
            long previous = PacketsWritten;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int result = av_bsf_receive_packet(filter, filtered);
                if (flush ? result == AVERROR_EOF : result == AVERROR(EAGAIN))
                {
                    return previous != PacketsWritten;
                }

                Check(result, "Receive metadata filter packet");
                // B フレームの PTS は順不同。送信済みの値との一対一対応と、DTS の増加を別々に検査する。
                if (!outstanding.Remove(filtered->pts) || filtered->dts <= lastDts)
                {
                    throw new InvalidDataException($"Unexpected encoded timestamp PTS={filtered->pts}, DTS={filtered->dts}.");
                }

                lastDts = filtered->dts;
                if (filtered->duration <= 0)
                {
                    filtered->duration = 1;
                }
                av_packet_rescale_ts(filtered, filter->time_base_out, file->streams[0]->time_base);
                filtered->stream_index = 0;
                Check(av_interleaved_write_frame(file, filtered), "Write MP4 packet");
                PacketsWritten++;
            }
        }

        internal void Complete(CancellationToken token)
        {
            Write(null, token);
            if (outstanding.Count != 0)
            {
                throw new InvalidDataException($"The encoder did not return {outstanding.Count} frame(s).");
            }

            token.ThrowIfCancellationRequested();
            Check(av_write_trailer(file), "MP4 trailer");
            Check(avio_closep(&file->pb), "Close temporary MP4");
        }

        public void Dispose()
        {
            var packet = filtered;
            filtered = null;
            av_packet_free(&packet);
            var bsf = filter;
            filter = null;
            av_bsf_free(&bsf);
            if (file != null)
            {
                int close = avio_closep(&file->pb);
                avformat_free_context(file);
                file = null;
                Check(close, "Close temporary MP4");
            }
        }
    }
}

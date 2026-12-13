using FFmpeg.AutoGen;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Runtime
{
    internal readonly record struct FfmpegDecoderThreading(int Count, int Type)
    {
        private const int MaximumThreadsPerDecoder = 4;
        private const int MaximumExtraThreadsPerProcess = 6;
        private static int extraThreadsInUse;

        internal static int ExtraThreadLimit { get; } = Math.Clamp(Environment.ProcessorCount - 1, 0, MaximumExtraThreadsPerProcess);
        internal static int ExtraThreadsInUse => Volatile.Read(ref extraThreadsInUse);

        // プレビューと書き出しに共通する設定。両方で改善と出力一致を確認した H.264 に限る。
        internal static FfmpegDecoderThreading ForCodec(AVCodecID codec) => codec == AVCodecID.AV_CODEC_ID_H264
            ? new(2, ffmpeg.FF_THREAD_FRAME)
            : new(1, 0);

        internal unsafe int ConfigureDecoder(AVCodecContext* decoder, AVCodec* codec, bool useHardwareDecoder)
        {
            decoder->thread_count = 1;
            if (useHardwareDecoder || Count <= 1)
            {
                return 0;
            }

            var capability = Type switch
            {
                ffmpeg.FF_THREAD_SLICE => ffmpeg.AV_CODEC_CAP_SLICE_THREADS,
                ffmpeg.FF_THREAD_FRAME => ffmpeg.AV_CODEC_CAP_FRAME_THREADS,
                _ => 0,
            };
            if (capability == 0 || (codec->capabilities & capability) == 0)
            {
                return 0;
            }

            var threadCount = Math.Min(Count, MaximumThreadsPerDecoder);
            // slice は呼び出し元も処理する。frame は要求数のワーカーを追加で作る。
            var extraThreads = Type == ffmpeg.FF_THREAD_FRAME ? threadCount : threadCount - 1;
            while (true)
            {
                var inUse = ExtraThreadsInUse;
                if (extraThreads > ExtraThreadLimit - inUse)
                {
                    return 0;
                }

                if (Interlocked.CompareExchange(ref extraThreadsInUse, inUse + extraThreads, inUse) == inUse)
                {
                    decoder->thread_type = Type;
                    decoder->thread_count = threadCount;
                    return extraThreads;
                }
            }
        }

        internal static void Release(int extraThreads)
        {
            if (extraThreads != 0)
            {
                Interlocked.Add(ref extraThreadsInUse, -extraThreads);
            }
        }
    }
}

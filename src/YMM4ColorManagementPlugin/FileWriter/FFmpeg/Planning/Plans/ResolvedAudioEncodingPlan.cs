namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    internal sealed record ResolvedAudioEncodingPlan(string Codec, string Encoder, int InputHz, int OutputHz, int Channels,
        string SampleFormat, int SignificantBits, string Dither, string RateControl, int Bitrate, int CompressionLevel);

    /// <summary>セッションが実際に受け取ったフレーム数とサンプル数から確定した、変更不可の音声出力区間です。</summary>
    internal sealed record ResolvedAudioSpan(long InputSamples, long OutputSamples)
    {
        internal static ResolvedAudioSpan Create(ResolvedAudioEncodingPlan plan, WriterMedia media, long inputFrames, long receivedSamples, bool hasVideo)
        {
            if (inputFrames < 0 || receivedSamples < 0 || !hasVideo && receivedSamples == 0)
            {
                throw new FormatException("Cannot resolve an empty or negative audio span.");
            }

            static long Ceiling(System.Numerics.BigInteger numerator, System.Numerics.BigInteger denominator) => checked((long)((numerator + denominator - 1) / denominator));
            return hasVideo ? new(Ceiling((System.Numerics.BigInteger)inputFrames * media.FpsDenominator * plan.InputHz, media.FpsNumerator),
                Ceiling((System.Numerics.BigInteger)inputFrames * media.FpsDenominator * plan.OutputHz, media.FpsNumerator)) :
                new(receivedSamples, Ceiling((System.Numerics.BigInteger)receivedSamples * plan.OutputHz, plan.InputHz));
        }
    }
}

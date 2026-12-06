namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Resolution
{
    internal static class AudioEncodingPlanResolver
    {
        internal static ResolvedAudioEncodingPlan Resolve(WriterConfiguration c, WriterMedia media)
        {
            media.Validate();
            AudioControl.Validate(c);
            if (!c.AudioEnabled)
            {
                throw new FormatException("Audio output is disabled.");
            }
            // Opus は 48 kHz に揃える。他のコーデックでは設定値 0 の場合に入力の周波数を使う。
            int hz = c.AudioCodec == "opus" ? 48000 : c.AudioSampleRate == 0 ? media.SampleRate : c.AudioSampleRate;
            if (c.AudioCodec == "aac" && !new[] { 7350, 8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000, 64000, 88200, 96000 }.Contains(hz)
                || c.AudioCodec is "flac" or "pcm" && !new[] { 44100, 48000, 88200, 96000 }.Contains(hz))
            {
                throw new FormatException("Project audio frequency is unsupported; select a fixed supported frequency.");
            }

            string format = c.AudioCodec is "aac" or "opus" ? "f32" : c.AudioSampleFormat;
            int bits = format switch
            {
                "s16" => 16,
                "s24" => 24,
                _ => 32
            };
            string dither = format == "f32" ? "none" : c.AudioDither == "auto" ? bits == 16 ? "tpdf" : "none" : c.AudioDither;
            var options = EncoderOptions.Parse(c.AudioOptions, OptionStream.Audio, false).Values;
            int bitrate = options.TryGetValue("b:a", out var explicitBitrate) ? int.Parse(explicitBitrate, System.Globalization.CultureInfo.InvariantCulture) : c.AudioBitrate;
            return new(c.AudioCodec, AudioControl.Encoder(c), media.SampleRate, hz, c.AudioChannels, format, bits, dither,
                c.AudioCodec is "flac" or "pcm" ? "lossless" : c.AudioRateControl, c.AudioCodec is "aac" or "opus" ? bitrate : 0, c.AudioCodec == "flac" ? c.AudioCompressionLevel : 0);
        }
    }
}

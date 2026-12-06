namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration
{
    /// <summary>選択された音声設定の値です。ホストオブジェクト、ファイル、エンコーダープロセスから独立しています。</summary>
    internal static class AudioControl
    {
        internal static WriterConfiguration Effective(WriterConfiguration c)
        {
            bool enabled = c.AudioEnabled, integer = enabled && c.AudioCodec is "flac" or "pcm" && c.AudioSampleFormat != "f32";
            return c with
            {
                AudioCodec = enabled ? c.AudioCodec : "aac",
                AudioRateControl = !enabled ? "abr" : c.AudioCodec is "aac" or "opus" ? c.AudioRateControl : "lossless",
                AudioChannels = enabled ? c.AudioChannels : 2,
                AudioSampleRate = !enabled ? 0 : c.AudioCodec == "opus" ? 48000 : c.AudioSampleRate,
                AudioBitrate = enabled && c.AudioCodec is "aac" or "opus" ? c.AudioBitrate : 192000,
                AudioSampleFormat = enabled && c.AudioCodec is "flac" or "pcm" ? c.AudioSampleFormat : "f32",
                AudioCompressionLevel = enabled && c.AudioCodec == "flac" ? c.AudioCompressionLevel : 5,
                AudioDither = !integer ? "none" : c.AudioDither == "auto" ? c.AudioSampleFormat == "s16" ? "tpdf" : "none" : c.AudioDither,
                AudioOptions = enabled ? c.AudioOptions : "",
            };
        }
        internal static string Encoder(WriterConfiguration c) => c.AudioCodec switch
        {
            "aac" => "aac",
            "opus" => "libopus",
            "flac" => "flac",
            "pcm" => c.AudioSampleFormat switch { "s16" => "pcm_s16le", "s24" => "pcm_s24le", "f32" => "pcm_f32le", _ => throw new FormatException("Unsupported PCM sample format.") },
            _ => throw new FormatException("Unsupported audio codec."),
        };
        internal static void Validate(WriterConfiguration c)
        {
            if (!c.AudioEnabled)
            {
                return;
            }

            _ = Encoder(c);
            if (c.AudioChannels is not 1 and not 2)
            {
                throw new FormatException("Audio channels must be mono or stereo.");
            }

            if (c.Container == "mp4" && c.AudioCodec != "aac")
            {
                throw new FormatException("MP4 audio requires AAC-LC; select MKV for this codec.");
            }

            if (c.AudioCodec == "aac" && (c.AudioRateControl != "abr" || c.AudioBitrate is < 8000 or > 512000))
            {
                throw new FormatException("Invalid AAC rate control or bitrate.");
            }

            if (c.AudioCodec == "opus" && (!new[] { "vbr", "cvbr", "cbr" }.Contains(c.AudioRateControl) || c.AudioBitrate < (c.AudioChannels == 1 ? 6000 : 12000) || c.AudioBitrate > (c.AudioChannels == 1 ? 256000 : 510000)))
            {
                throw new FormatException("Invalid Opus rate control or bitrate.");
            }

            if (c.AudioCodec == "flac" && (c.AudioSampleFormat is not "s16" and not "s24" || c.AudioCompressionLevel is < 0 or > 12))
            {
                throw new FormatException("Invalid FLAC sample format or compression level.");
            }

            if (c.AudioDither is not "auto" and not "none" and not "tpdf")
            {
                throw new FormatException("Unsupported audio dither.");
            }

            if (c.AudioSampleRate != 0 && !new[] { 44100, 48000, 88200, 96000 }.Contains(c.AudioSampleRate))
            {
                throw new FormatException("Unsupported audio sample rate.");
            }

            if (c.AudioCodec == "aac" && c.AudioSampleRate is not 0 and not 44100 and not 48000)
            {
                throw new FormatException("AAC supports fixed 44.1 or 48 kHz.");
            }

            if (c.AudioCodec == "opus" && c.AudioSampleRate is not 0 and not 48000)
            {
                throw new FormatException("Opus output is fixed at 48 kHz.");
            }

            if (c.AudioCodec != "aac" && !string.IsNullOrWhiteSpace(c.AudioOptions))
            {
                throw new FormatException("AAC additions cannot be applied to another audio codec.");
            }
        }
    }
}

using System.Globalization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings
{
    internal sealed record AudioDraft(string Mode, string Channels, string Bitrate, string Hz, string Format, string Compression, string Dither, string Additions);

    /// <summary>画面が所有する音声設定の編集中の文字列です。永続履歴には検証済みの値だけを保存します。</summary>
    internal sealed class WriterAudioEditState
    {
        private readonly Dictionary<string, AudioDraft> drafts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AudioDraft> shared = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> lastCodecs = new(StringComparer.Ordinal);
        internal WriterAudioHistoryValues History
        {
            get; private set;
        }
        internal WriterAudioEditState(WriterAudioHistoryValues history, WriterConfiguration initial)
        {
            _ = WriterAudioHistory.Read(history);
            History = WriterAudioHistory.Remember(history, initial);
        }
        internal void Capture(string codec, AudioDraft draft, string container)
        {
            drafts[codec + "/" + draft.Mode + "/" + draft.Channels] = draft;
            shared[codec] = draft;
            lastCodecs[container] = codec;
        }
        internal string LastCodec(string container) => container == "mp4" ? "aac" : lastCodecs.GetValueOrDefault(container, WriterAudioHistory.LastCodec(History, container));
        internal AudioDraft Restore(WriterConfiguration common, string codec, string? mode = null, int? channels = null)
        {
            if (shared.TryGetValue(codec, out var previous))
            {
                mode ??= previous.Mode;
                channels ??= int.Parse(previous.Channels, CultureInfo.InvariantCulture);
            }
            var saved = WriterAudioHistory.Restore(History, common, codec, mode, channels);
            var initial = From(saved);
            var draft = drafts.GetValueOrDefault(codec + "/" + initial.Mode + "/" + initial.Channels) ?? initial;
            if (previous is not null)
            {
                draft = draft with
                {
                    Hz = previous.Hz,
                    Format = previous.Format,
                    Compression = previous.Compression,
                    Dither = previous.Dither,
                    Additions = previous.Additions
                };
            }

            return draft;
        }
        internal void Accept(WriterAudioHistoryValues history) => History = history;
        internal void ClearTarget(WriterConfiguration c)
        {
            foreach (string key in drafts.Keys.Where(k => k.StartsWith(c.AudioCodec + "/", StringComparison.Ordinal)).ToArray())
            {
                drafts.Remove(key);
            }

            shared.Remove(c.AudioCodec);
        }
        internal void ReplaceTarget(WriterConfiguration c, WriterAudioHistoryValues history)
        {
            History = WriterAudioHistory.ReplaceTarget(History, history, c);
            ClearTarget(c);
            lastCodecs[c.Container] = c.AudioCodec;
        }
        internal void ClearSelected(WriterConfiguration c)
        {
            drafts.Remove(c.AudioCodec + "/" + c.AudioRateControl + "/" + c.AudioChannels);
            shared[c.AudioCodec] = From(c);
            lastCodecs[c.Container] = c.AudioCodec;
        }
        internal static AudioDraft From(WriterConfiguration c) => new(c.AudioRateControl, c.AudioChannels.ToString(CultureInfo.InvariantCulture), (c.AudioBitrate / 1000d).ToString("G", CultureInfo.InvariantCulture), c.AudioSampleRate.ToString(CultureInfo.InvariantCulture), c.AudioSampleFormat, c.AudioCompressionLevel.ToString(CultureInfo.InvariantCulture), c.AudioDither, WriterCommands.Additions(c).Audio);
    }
}

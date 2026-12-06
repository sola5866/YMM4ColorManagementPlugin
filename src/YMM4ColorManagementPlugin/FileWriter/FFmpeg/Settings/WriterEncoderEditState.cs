using System.Globalization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings
{
    internal sealed record EncoderDraft(string Quality, string Bitrate, string Maximum, string Buffer, string Speed, string Gop, string BFrames, string BitDepth = "", string PixelFormat = "");

    /// <summary>画面内の未確定入力です。検証済みの変更不可の値だけを設定に反映します。</summary>
    internal sealed class WriterEncoderEditState
    {
        private readonly Dictionary<string, EncoderDraft> drafts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Speed, string Gop, string BFrames, string BitDepth, string PixelFormat)> shared = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> lastModes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> lastCodecs = new(StringComparer.Ordinal);
        internal WriterVideoHistory History
        {
            get; private set;
        }
        internal WriterEncoderEditState(WriterVideoHistory history, WriterConfiguration initial)
        {
            History = history;
            _ = WriterEncoderHistory.Read(history);
            History = WriterEncoderHistory.Remember(History, initial);
        }
        internal void Capture(string backend, string codec, string mode, EncoderDraft draft, string? av1Encoder = null)
        {
            string key = WriterEncoderHistory.Key(WriterEncoderHistory.Select(new(), backend, codec, av1Encoder));
            drafts[key + "|" + mode] = draft;
            shared[key] = (draft.Speed, draft.Gop, draft.BFrames, draft.BitDepth, draft.PixelFormat);
            lastModes[key] = mode;
            lastCodecs[backend] = codec;
        }
        internal (string Mode, EncoderDraft Draft) Restore(WriterConfiguration common, string backend, string codec, string? mode = null, string? av1Encoder = null)
        {
            string key = WriterEncoderHistory.Key(WriterEncoderHistory.Select(common, backend, codec, av1Encoder));
            mode ??= lastModes.GetValueOrDefault(key);
            var saved = WriterEncoderHistory.Restore(History, common, backend, codec, mode, av1Encoder);
            mode = EncoderControl.Mode(saved);
            var draft = drafts.GetValueOrDefault(key + "|" + mode) ?? From(saved);
            if (shared.TryGetValue(key, out var value))
            {
                draft = draft with
                {
                    Speed = value.Speed,
                    Gop = value.Gop,
                    BFrames = value.BFrames,
                    BitDepth = value.BitDepth,
                    PixelFormat = value.PixelFormat
                };
            }

            return (mode, draft);
        }
        internal void Accept(WriterVideoHistory history) => History = history;
        internal bool HasTarget(string backend, string codec, string? av1Encoder = null)
        {
            string key = WriterEncoderHistory.Key(WriterEncoderHistory.Select(new(), backend, codec, av1Encoder));
            return shared.ContainsKey(key) || WriterEncoderHistory.Read(History).ContainsKey(key);
        }
        internal string LastCodec(string backend, string fallback = "libx264") => lastCodecs.GetValueOrDefault(backend, WriterEncoderHistory.LastCodec(History, backend, fallback));
        internal void ReplaceTarget(WriterConfiguration preset, WriterVideoHistory presetHistory)
        {
            string key = WriterEncoderHistory.Key(preset);
            History = WriterEncoderHistory.ReplaceTarget(History, presetHistory, preset);
            ClearTargetDrafts(preset);
            lastCodecs[EncoderControl.Backend(preset)] = preset.Codec;
        }
        internal void ClearTargetDrafts(WriterConfiguration preset)
        {
            string key = WriterEncoderHistory.Key(preset);
            foreach (string draft in drafts.Keys.Where(k => k.StartsWith(key + "|", StringComparison.Ordinal)).ToArray())
            {
                drafts.Remove(draft);
            }

            shared.Remove(key);
            lastModes.Remove(key);
        }
        internal void ClearSelectedDraft(WriterConfiguration selected)
        {
            string key = WriterEncoderHistory.Key(selected);
            drafts.Remove(key + "|" + EncoderControl.Mode(selected));
            var value = From(selected);
            shared[key] = (value.Speed, value.Gop, value.BFrames, value.BitDepth, value.PixelFormat);
            lastModes[key] = EncoderControl.Mode(selected);
            lastCodecs[EncoderControl.Backend(selected)] = selected.Codec;
        }
        internal static EncoderDraft From(WriterConfiguration c) => new(N(c.Crf), N(c.VideoBitrate / 1000000d), N(c.MaximumVideoBitrate / 1000000d), c.VbvBufferBits is { } v ? N(v / 1000000d) : "", EncoderControl.Speed(c), c.GopFrames is { } g ? N(g) : "", c.BFrames is { } b ? N(b) : "", N(c.BitDepth), c.PixelFormat);
        private static string N(object value) => Convert.ToString(value, CultureInfo.InvariantCulture)!;
    }
}

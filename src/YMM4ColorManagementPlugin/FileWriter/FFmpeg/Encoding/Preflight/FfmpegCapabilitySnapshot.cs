namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Preflight
{
    /// <summary>選択された実行ファイルと設定で確認した機能情報です。実行資源を保持しません。</summary>
    internal sealed record FfmpegCapabilitySnapshot(
        IReadOnlyDictionary<string, IReadOnlySet<string>> VideoPixelFormats,
        IReadOnlySet<string> AudioEncoders, IReadOnlySet<string> Muxers);

    internal static class FfmpegCapabilityPolicy
    {
        internal static void RequireSelected(FfmpegCapabilitySnapshot snapshot, string? videoEncoder, ResolvedOutputTarget target,
            string? inputPixelFormat, string? audioEncoder)
        {
            if (!snapshot.Muxers.Contains(target.Container.Muxer))
            {
                throw new IOException(Localization.WriterResources.Get("OutputMuxerMissing", null, target.Container.Token.ToUpperInvariant()));
            }

            if (audioEncoder is not null && !snapshot.AudioEncoders.Contains(audioEncoder))
            {
                throw new IOException(Localization.WriterResources.Get("AudioEncoderMissing", null, audioEncoder));
            }

            if (videoEncoder is null)
            {
                return;
            }

            if (!snapshot.VideoPixelFormats.TryGetValue(videoEncoder, out var pixels))
            {
                throw new IOException(Localization.WriterResources.Get("VideoEncoderMissing", null, videoEncoder));
            }

            if (inputPixelFormat is not null && !pixels.Contains(inputPixelFormat))
            {
                throw new FormatException(Localization.WriterResources.Get("EncoderPixelFormatUnavailable", null, videoEncoder, inputPixelFormat));
            }
        }
    }
}

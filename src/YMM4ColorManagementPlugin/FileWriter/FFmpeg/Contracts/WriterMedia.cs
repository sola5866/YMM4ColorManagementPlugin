namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Contracts
{
    /// <summary>ホストが渡したメディア条件はファクトリーで確定し、再利用するプリセットには保存しません。</summary>
    internal sealed record WriterMedia(int Width, int Height, int FpsNumerator, int FpsDenominator, int SampleRate)
    {
        internal void Validate()
        {
            if (Width < 1 || Height < 1)
            {
                throw new FormatException("Output requires positive dimensions.");
            }

            _ = checked(Width * Height * 8);
            if (FpsNumerator <= 0 || FpsDenominator <= 0 || SampleRate is < 8000 or > 192000)
            {
                throw new FormatException("Invalid frame rate or audio sample rate.");
            }
        }
    }
}

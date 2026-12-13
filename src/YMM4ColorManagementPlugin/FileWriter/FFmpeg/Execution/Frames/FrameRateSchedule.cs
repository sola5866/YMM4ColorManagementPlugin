namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Frames
{
    /// <summary>入力区間の両端で出力枚数を引き、端数 FPS でも選択する入力位置を保ちます。</summary>
    internal readonly record struct FrameRateSchedule(RationalFrameRate Input, RationalFrameRate Output)
    {
        internal long RepeatCount(long sequence) =>
            Input.OutputCount(checked(sequence + 1), Output) - Input.OutputCount(sequence, Output);
    }
}

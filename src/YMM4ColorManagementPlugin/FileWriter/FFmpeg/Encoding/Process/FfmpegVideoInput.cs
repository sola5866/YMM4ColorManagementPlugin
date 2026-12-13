namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Process
{
    /// <summary>専用の送信ワーカーが、パック済みの映像を一枚ずつ標準入力へ渡します。</summary>
    internal sealed class FfmpegVideoInput(Stream input, Action kill, CancellationToken cancellation, TimeSpan timeout)
    {
        private readonly Lock ioGate = new();

        internal void Write(ReadOnlySpan<byte> frame)
        {
            lock (ioGate)
            {
                cancellation.ThrowIfCancellationRequested();

                // 取消ではプロセス所有者が、期限切れではここが読み手を停止させる。
                // 同期書き込みから戻るまでワーカーが配列を保持し、次のフレームへの再貸出しを防ぐ。
                using var deadline = new CancellationTokenSource(timeout);
                try
                {
                    using var interrupt = deadline.Token.UnsafeRegister(static state => ((Action)state!).Invoke(), kill);
                    input.Write(frame);
                }
                catch (IOException error) when (deadline.IsCancellationRequested)
                {
                    throw new TimeoutException("FFmpeg did not consume a video frame in time.", error);
                }

                cancellation.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested)
                {
                    throw new TimeoutException("FFmpeg did not consume a video frame in time.");
                }
            }
        }

        internal void Close()
        {
            // 取消時も、進行中の書き込みが完了してからハンドルを閉じる。
            lock (ioGate)
            {
                input.Close();
            }
        }
    }
}

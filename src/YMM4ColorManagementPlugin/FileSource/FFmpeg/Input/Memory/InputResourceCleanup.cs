namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory
{
    internal static class InputResourceCleanup
    {
        /// <summary>解放に失敗した場合は、残りの資源を解放できるよう例外の一覧に追加する。</summary>
        internal static void TryDispose(Action dispose, List<Exception> errors)
        {
            try
            {
                dispose();
            }
            catch (Exception error)
            {
                errors.Add(error);
            }
        }
    }
}

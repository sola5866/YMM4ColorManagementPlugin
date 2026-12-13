// ファイル読み取りの受付を閉じた後は、既に受理した読み取りがすべて抜けるまで終了を待つ。
namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private readonly TaskCompletionSource fileReadDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool fileReadsEnabled;
        private int activeFileReads;
        private bool fileReadsStopped;

        internal Task StopFileReads()
        {
            lock (gate)
            {
                fileReadsStopped = true;
                if (activeFileReads == 0)
                {
                    fileReadDrain.TrySetResult();
                }

                return fileReadDrain.Task;
            }
        }

        private bool TryEnterFileRead()
        {
            lock (gate)
            {
                if (!fileReadsEnabled || !installed || closing ||
                    ((fileReadsStopped || !host.FeatureAdmissionOpen) && !host.Exports.HasAdmittedOperation))
                {
                    return false;
                }

                activeFileReads++;
                return true;
            }
        }

        private void ExitFileRead()
        {
            lock (gate)
            {
                activeFileReads--;
                if (fileReadsStopped && activeFileReads == 0)
                {
                    fileReadDrain.TrySetResult();
                }
            }
        }
    }
}

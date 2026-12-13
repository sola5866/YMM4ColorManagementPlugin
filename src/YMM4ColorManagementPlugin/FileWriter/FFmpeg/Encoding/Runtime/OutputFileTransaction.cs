using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Audio;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Runtime
{
    /// <summary>出力先と同じディレクトリの一時ファイルを所有し、完成した一つだけを確定します。</summary>
    internal sealed class OutputFileTransaction : IDisposable
    {
        private readonly string finalPath;
        private readonly string prefix;
        private bool committed;

        internal string VideoPath { get; }
        internal string? AudioPath { get; private set; }
        internal string CompletedPath { get; }

        internal OutputFileTransaction(string path, string container, OutputFinalizationPlan plan)
        {
            finalPath = Path.GetFullPath(path);
            if (Directory.Exists(finalPath))
            {
                throw new IOException("The output path is an existing directory.");
            }

            prefix = finalPath + ".partial." + Guid.NewGuid().ToString("N");
            VideoPath = prefix + ".video.mp4";
            CompletedPath = plan.RequiresMux ? prefix + "." + container : VideoPath;
        }

        internal AudioSampleSpool OpenAudio()
        {
            string path = prefix + ".f32";
            var spool = new AudioSampleSpool(path);
            AudioPath = path;
            return spool;
        }

        internal void CheckCompletedOutput()
        {
            var completed = new FileInfo(CompletedPath);
            if (!completed.Exists || completed.Length == 0)
            {
                throw new IOException("FFmpeg produced no completed output.");
            }

            // 中間ファイルの削除に失敗したときも、既存の出力先を残す。
            DeleteInputs();
        }

        internal void CommitOutput(CancellationToken cancellation)
        {
            if (committed)
            {
                return;
            }

            cancellation.ThrowIfCancellationRequested();
            File.Move(CompletedPath, finalPath, overwrite: true);
            committed = true;
        }

        private void DeleteInputs()
        {
            try
            {
                if (AudioPath is not null)
                {
                    File.Delete(AudioPath);
                    AudioPath = null;
                }
            }
            finally
            {
                if (VideoPath != CompletedPath)
                {
                    File.Delete(VideoPath);
                }
            }
        }

        public void Dispose()
        {
            if (!committed)
            {
                try
                {
                    DeleteInputs();
                }
                finally
                {
                    File.Delete(CompletedPath);
                }
            }
        }
    }
}

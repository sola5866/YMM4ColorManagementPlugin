using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.FileWriter
{
    /// <summary>画素は同期呼び出しの間だけ借用します。キューに積む処理には、処理側が所有する格納領域が必要です。</summary>
    internal sealed record VideoFileWriterFrame(IColorFrame Pixels, int FrameIndex, long Sequence);

    /// <summary>接続に成功した一回の Writer 操作と、そのときに確定したプロジェクト色です。</summary>
    internal sealed class VideoFileWriterColorContext
    {
        internal VideoFileWriterColorContext(string operationToken, ProjectColorContext projectColor, int width, int height)
            : this(operationToken, projectColor, width, height, null)
        {
        }

        internal VideoFileWriterColorContext(string operationToken, ProjectColorContext projectColor, int width, int height,
            IResourceMemoryHost? resourceMemory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationToken);
            ArgumentNullException.ThrowIfNull(projectColor);
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(width));
            }

            ResourceMemory = resourceMemory;
            OperationToken = operationToken;
            ProjectColor = projectColor;
            Width = width;
            Height = height;
        }
        internal IResourceMemoryHost? ResourceMemory
        {
            get;
        }
        public string OperationToken
        {
            get;
        }
        public ProjectColorContext ProjectColor
        {
            get;
        }
        public int Width
        {
            get;
        }
        public int Height
        {
            get;
        }
    }

    internal interface IColorManagedVideoFileWriter : IDisposable
    {
        /// <summary>固定されたプロジェクト出力色の FP32 RGB を受け取ります。既定では作業色の FP32 RGB を受け取ります。</summary>
        bool UseProjectOutput => false;

        void Attach(VideoFileWriterColorContext context, CancellationToken cancellationToken);
        void WriteVideo(VideoFileWriterFrame frame);
        void InputClosed();
        void FinalizeOutput();
        void CommitOutput();
        void AbortOutput(Exception? error);
        /// <summary>所有する処理と資源がすべて終了したことを示す、確定した証明です。
        /// 出力エラーはコールバックが報告します。完了確認が失敗またはキャンセルされた場合はネイティブ資源を解体できません。</summary>
        Task Completion
        {
            get;
        }
    }
}

using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileWriter;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>映像コールバック中だけ使える、乗算済み FP32 のビットマップです。</summary>
    public readonly ref struct ColorBitmapView
    {
        private readonly WriterBitmapBorrow? borrow;

        internal ColorBitmapView(WriterBitmapBorrow borrow) => this.borrow = borrow;

        private WriterBitmapBorrow Borrow => borrow ?? throw new InvalidOperationException("Writer frame is not available.");

        public ID2D1Bitmap1 Bitmap => Borrow.Bitmap;

        /// <summary>借用面の物理寸法と論理描画範囲です。</summary>
        public ColorSurfaceDescription Description => Borrow.Description;

        /// <summary>この面の画素と同じ更新で発行された色情報です。</summary>
        public ColorGraphInfo Info => Borrow.Info;

        public IGraphicsDevicesAndContext GraphicsDevices => Borrow.Devices;
    }

    /// <summary>標準の Writer ファクトリーから生成し、ホストが選んだ色付き映像を同期で受け取ります。</summary>
    public interface IColorVideoFileWriter : IVideoFileWriter
    {
        TimelineRgbSpace VideoInput { get; }
        void PrepareColor(ColorWriterSessionInfo info, CancellationToken cancellationToken);
        void WriteColorManagedVideo(scoped ColorBitmapView frame);

        /// <summary>映像と音声を締め切り、確定前の出力を仕上げます。</summary>
        void CompleteInput();

        /// <summary>仕上げ済みの出力を確定します。失敗時は既存の出力を保持します。</summary>
        void CommitOutput();

        void AbortOutput(Exception? error);

        /// <summary>Dispose の後で、Writer が所有する処理と資源の返却が完了したときに終了します。</summary>
        Task Completion { get; }
    }

    // ビットマップを借りたスレッドとコールバックの有効期間を照合する。
    internal sealed class WriterBitmapBorrow(IGraphicsDevicesAndContext devices, ID2D1Bitmap1 bitmap,
        ColorSurfaceDescription description, ColorGraphInfo info) : IDisposable
    {
        private readonly int callbackThread = Environment.CurrentManagedThreadId;
        private bool active = true;

        internal bool BitmapAccessed { get; private set; }
        internal ID2D1Bitmap1 Bitmap
        {
            get
            {
                if (!active || Environment.CurrentManagedThreadId != callbackThread)
                {
                    throw new InvalidOperationException("Writer bitmap callback has ended or moved to another thread.");
                }

                BitmapAccessed = true;
                return bitmap;
            }
        }

        internal ColorSurfaceDescription Description => description;
        internal ColorGraphInfo Info => info;
        internal IGraphicsDevicesAndContext Devices => devices;

        public void Dispose() => active = false;
    }
}

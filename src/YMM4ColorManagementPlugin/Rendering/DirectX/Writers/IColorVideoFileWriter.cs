using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileWriter;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>映像コールバック中だけ使える、乗算済み FP32 のビットマップです。</summary>
    public readonly ref struct ColorBitmapView
    {
        private readonly WriterBitmapBorrow? borrow;

        internal ColorBitmapView(WriterBitmapBorrow borrow) => this.borrow = borrow;

        internal WriterBitmapBorrow Borrow => borrow ?? throw new InvalidOperationException("Writer frame is not available.");

        public ID2D1Bitmap1 Bitmap => Borrow.Bitmap;
        public PixelImageDescription Description => Borrow.Description;
        public ColorSpace ColorSpace => Borrow.ColorSpace;
        public ColorUpdateId UpdateId => Borrow.UpdateId;
        public IGraphicsDevicesAndContext GraphicsDevices => Borrow.Devices;
    }

    /// <summary>標準の Writer ファクトリーから生成し、ホストが選んだ色付き映像を同期で受け取ります。</summary>
    public interface IColorVideoFileWriter : IVideoFileWriter
    {
        TimelineRgbSpace VideoInput { get; }
        void PrepareColor(ColorWriterSessionInfo info, CancellationToken cancellationToken);
        void WriteColorManagedVideo(ColorBitmapView frame);

        /// <summary>映像と音声を締め切り、確定前の出力を仕上げます。</summary>
        void CompleteInput();

        /// <summary>仕上げ済みの出力を確定します。失敗時は既存の出力を保持します。</summary>
        void CommitOutput();

        void AbortOutput(Exception? error);

        /// <summary>Dispose の後で、Writer が所有する処理と資源の返却が完了したときに終了します。</summary>
        Task Completion { get; }
    }

    // 同梱アダプターが共有の GPU 予算と既存のエンコード計画を使うための内部接続。
    internal interface IWriterHostServices
    {
        void UseHostServices(VideoFileWriterColorContext context);
    }

    // 読取り用の借用はコールバックが閉じると一斉に無効化する。
    internal sealed class WriterBitmapBorrow(IColorManagementHost? owner, IGraphicsDevicesAndContext devices,
        ID2D1Bitmap1 bitmap, PixelImageDescription description, ColorSpace space, ColorUpdateId updateId,
        ColorFrameInfo issued, int frameIndex, long sequence, Action abandon) : IDisposable
    {
        private readonly int callbackThread = Environment.CurrentManagedThreadId;
        private List<FrameLease>? active = [];

        internal ID2D1Bitmap1 Bitmap => active is not null && Environment.CurrentManagedThreadId == callbackThread
            ? bitmap : throw new InvalidOperationException("Writer bitmap callback has ended or moved to another thread.");
        internal PixelImageDescription Description => description;
        internal ColorSpace ColorSpace => space;
        internal ColorUpdateId UpdateId => updateId;
        internal IGraphicsDevicesAndContext Devices => devices;
        internal ColorFrameInfo Issued => issued;
        internal int FrameIndex => frameIndex;
        internal long Sequence => sequence;
        internal void Quarantine() => abandon();

        internal ColorResult<FrameLease> Acquire(ColorGraphicsSession graphics)
        {
            if (Environment.CurrentManagedThreadId != callbackThread)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.WrongThread);
            }
            if (active is null)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.StaleUpdate);
            }
            if (owner is null || !graphics.MatchesWriter(owner, devices.DeviceContext))
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.WrongDevice);
            }

            var hold = new FrameImageHold(bitmap.QueryInterface<ID2D1Image>(), []);
            var lease = new FrameLease(graphics, hold, description, space, ColorOrigin.Known, updateId,
                toneOutputPeakNits: null, writerBorrow: true);
            active.Add(lease);
            return ColorResult<FrameLease>.Ok(lease);
        }

        public void Dispose()
        {
            var ending = active;
            active = null;
            if (ending is not null)
            {
                foreach (var frame in ending)
                {
                    frame.Dispose();
                }
            }
        }
    }
}

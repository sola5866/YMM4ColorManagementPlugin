using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileWriter;
using YMM4ColorManagementPlugin.ColorPipeline.Export.Execution;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;

namespace YMM4ColorManagementPlugin.Integration.FileWriter.FrameDelivery
{
    /// <summary>YMM4 のビットマップコールバックを、書き出し操作に発行済みのフレームと対応付けます。
    /// 受信側と終了の全呼び出しは、パイプラインセッションが所有します。</summary>
    internal sealed class WriterNativeFacade(IVideoFileWriter native, WriterSession session, TypedWriterReceiver? typed) : IVideoFileWriter3
    {
        private readonly object gate = new();
        private readonly object writerInput = new();
        private nint expectedBitmap;
        private ResourceStamp resource;
        private long sequence;
        private IGraphicsDevicesAndContext? graphics;
        private bool nativeInputClosed;
        internal WriterHostMetrics? Metrics { get; } = WriterHostMetrics.TryCreate();
        public VideoFileWriterSupportedStreams SupportedStreams => native.SupportedStreams;
        public bool IsGpuFrameSupported => true;
        internal void PrepareCallback(ID2D1Bitmap borrowed, ResourceStamp callbackResource, long expectedSequence, IGraphicsDevicesAndContext devices)
        {
            using var bitmap = borrowed.QueryInterface<ID2D1Bitmap1>();
            lock (gate)
            {
                if (expectedBitmap != 0 || !callbackResource.IsValid)
                {
                    throw new InvalidOperationException("Writer callback correspondence changed.");
                }

                expectedBitmap = bitmap.NativePointer;
                resource = callbackResource;
                sequence = expectedSequence;
                graphics = devices;
            }
        }
        public void WriteVideo(ID2D1Bitmap1 frame)
        {
            ResourceStamp callback;
            long expected;
            IGraphicsDevicesAndContext? devices;
            lock (gate)
            {
                if (expectedBitmap == 0 || expectedBitmap != frame.NativePointer)
                {
                    throw new InvalidOperationException("Writer callback bitmap differs.");
                }

                expectedBitmap = 0;
                callback = resource;
                expected = sequence;
                devices = graphics;
                graphics = null;
            }

            if (typed is null)
            {
                session.WriteVideo(callback, expected);
            }
            else
            {
                lock (writerInput)
                {
                    RequireNativeInput();
                    typed.WithGraphics(devices!, () => session.WriteVideo(callback, expected, checkCancellationAfterCallback: false));
                }
            }
        }
        public void WriteVideo(byte[] frame) => throw new NotSupportedException("Managed video requires a GPU callback.");
        public void WriteAudio(float[] samples)
        {
            lock (writerInput)
            {
                RequireNativeInput();
                session.WriteAudio(samples, native.WriteAudio);
            }
        }

        // 描画失敗と同じフレームの音声入力が重なっても、外部 Writer への中止通知は
        // 音声コールバックの返却を待つ。確定処理の停止を解除する通常の Abort はここを通らない。
        internal void AbortFrame(Exception error)
        {
            lock (writerInput)
            {
                session.Abort(error);
            }
        }

        public void Dispose()
        {
            lock (writerInput)
            {
                nativeInputClosed = true;
                if (typed is null)
                {
                    session.InputClosed();
                }
                // 型付き Writer の終了は、標準ファイル操作の終了を観測した側が一度だけ呼ぶ。
            }
        }

        private void RequireNativeInput()
        {
            if (nativeInputClosed)
            {
                throw new InvalidOperationException("The native Writer input has closed.");
            }
        }
    }
}

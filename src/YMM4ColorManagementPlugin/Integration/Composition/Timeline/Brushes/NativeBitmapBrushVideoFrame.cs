using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline.Brushes
{
    internal sealed record FanFileBrushColor(SourceRgbDescription OutputColor, GpuEncodingProgram? DrawingEncoder = null);

    // 選択されたソースが画素の記憶領域と容量の予約を所有する。
    // 親の描画グラフが、不変のビットマップを GPU の最終利用が終わるまで借用し続ける。
    internal sealed class NativeBitmapBrushVideoFrame : IDirectXFrameNativeStorage
    {
        private sealed class Storage(ID2D1Bitmap1 bitmap, IDisposable owner, Action isolate, FanFileBrushColor? fanColor)
        {
            internal readonly ID2D1Bitmap1 Bitmap = bitmap;
            internal readonly IDisposable Owner = owner;
            internal readonly Action Isolate = isolate;
            internal readonly FanFileBrushColor? FanColor = fanColor;
            internal int References = 1;
            internal bool Isolated;
        }

        private Storage? storage;
        internal NativeBitmapBrushVideoFrame(ID2D1Bitmap1 bitmap, IDisposable owner, Action isolate, FanFileBrushColor? fanColor = null)
            : this(new Storage(bitmap, owner, isolate, fanColor)) { }
        private NativeBitmapBrushVideoFrame(Storage storage) => this.storage = storage;
        private Storage Current => Volatile.Read(ref storage) ?? throw new ObjectDisposedException(nameof(NativeBitmapBrushVideoFrame));
        internal ID2D1Bitmap1 Bitmap => Current.Bitmap;
        internal FanFileBrushColor? FanColor => Current.FanColor;

        internal NativeBitmapBrushVideoFrame Retain()
        {
            var held = Current;
            lock (held)
            {
                _ = Current;
                var retained = new NativeBitmapBrushVideoFrame(held);
                held.References = checked(held.References + 1);
                return retained;
            }
        }

        public void Isolate()
        {
            var held = Current;
            lock (held)
            {
                if (!held.Isolated)
                {
                    held.Isolate();
                    held.Isolated = true;
                }
            }
            Dispose();
        }

        public void Dispose()
        {
            var held = Interlocked.Exchange(ref storage, null);
            if (held is null)
            {
                return;
            }

            lock (held)
            {
                if (--held.References == 0)
                {
                    held.Owner.Dispose();
                }
            }
        }
    }
}

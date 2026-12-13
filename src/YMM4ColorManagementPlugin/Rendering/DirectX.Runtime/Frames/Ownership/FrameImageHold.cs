using System.Collections.Concurrent;
using Vortice.Direct2D1;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>別々の借用、採用済みグラフ、描画が一つの COM 参照を共有します。</summary>
    internal sealed class FrameImageHold(ID2D1Image ownedImage, IDisposable[] ownedDependencies,
        IDisposable? ownedStorage = null) : IColorSurfaceStorage
    {
        // 隔離先にはネイティブ画像と依存だけを残します。セッションや更新に対する権限は保持しません。
        private static readonly ConcurrentBag<FrameImageHold> isolated = [];
        private int references = 1;

        public ID2D1Image Image { get; } = ownedImage;

        public void Isolate() => isolated.Add(this);

        IColorSurfaceStorage IColorSurfaceStorage.Retain() => Retain();

        internal FrameImageHold Retain()
        {
            int count;
            do
            {
                count = Volatile.Read(ref references);
                ObjectDisposedException.ThrowIf(count == 0, this);
            }
            while (Interlocked.CompareExchange(ref references, checked(count + 1), count) != count);
            return this;
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref references) != 0)
            {
                return;
            }

            try
            {
                Image.Dispose();
            }
            finally
            {
                try
                {
                    ownedStorage?.Dispose();
                }
                finally
                {
                    foreach (var dependency in ownedDependencies)
                    {
                        dependency.Dispose();
                    }
                }
            }
        }
    }
}

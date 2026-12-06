using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Preview
{
    // 一つの不変な CPU バッファーを複数の読み手で共有できる。
    // 各自のスナップショットを別々に所有し、最後の一つが終了した時点で使用量を返却する。
    internal sealed class CompositeSnapshotPixels(byte[] ownedPixels, IDisposable reservation) : IDisposable
    {
        private readonly object gate = new();
        private byte[]? pixels = ownedPixels;
        private IDisposable? budget = reservation;
        private int references = 1;
        private int ownerDisposed;

        internal CompositeFrameCpuSnapshot CreateSnapshot(CompositeFrameInfo info, Action? returned = null)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(ownerDisposed != 0 || pixels is null, this);
                references = checked(references + 1);
                try
                {
                    return CompositeFrameCpuSnapshot.ShareOwnedPixels(info, pixels, () => { try { Release(); } finally { returned?.Invoke(); } });
                }
                catch { references--; throw; }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref ownerDisposed, 1) == 0)
            {
                Release();
            }
        }
        private void Release()
        {
            IDisposable? release = null;
            lock (gate)
            {
                if (--references == 0)
                {
                    pixels = null;
                    release = budget;
                    budget = null;
                }
            }
            release?.Dispose();
        }

        internal static CompositeFrameStatus TryGetLayout(int width, int height, long rowPitch, out int rowStride, out int byteLength)
        {
            rowStride = byteLength = 0;
            if (width <= 0 || height <= 0)
            {
                return CompositeFrameStatus.InvalidPixels;
            }

            try
            {
                rowStride = checked(width * 16);
                byteLength = checked(rowStride * height);
                if (byteLength > Array.MaxLength)
                {
                    return CompositeFrameStatus.ResourceLimit;
                }

                if (rowPitch < rowStride)
                {
                    return CompositeFrameStatus.InvalidPixels;
                }

                if (checked(rowPitch * height) > nint.MaxValue)
                {
                    return CompositeFrameStatus.ResourceLimit;
                }

                return CompositeFrameStatus.Success;
            }
            catch (OverflowException) { return CompositeFrameStatus.ResourceLimit; }
        }

    }

}

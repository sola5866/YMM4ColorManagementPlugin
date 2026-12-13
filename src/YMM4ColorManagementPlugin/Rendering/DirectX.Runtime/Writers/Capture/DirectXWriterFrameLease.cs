using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers
{
    /// <summary>素材グラフの実際の Draw が完了した作業 RGB のビットマップを、独立した実体として所有します。
    /// ファクトリーは完了確認待ちのビットマップを公開しません。</summary>
    internal sealed class DirectXWriterFrameLease : IColorFrame
    {
        private sealed class Owner(ID2D1Bitmap1 bitmap, ColorFrameInfo header, Action<ID2D1Bitmap1, bool>? release, DirectXBitmapAllocation? allocation)
        {
            internal readonly Action<ID2D1Bitmap1, bool>? Release = release;
            internal readonly DirectXBitmapAllocation? Allocation = allocation;
            internal readonly object Gate = new(); internal int References = 1; internal bool Quarantined;
            internal readonly ID2D1Bitmap1 Bitmap = bitmap; internal readonly ColorFrameInfo Info = header;
        }
        private Owner? owner;
        internal DirectXWriterFrameLease(ID2D1Bitmap1 ownedBitmap, ColorFrameInfo header, Action<ID2D1Bitmap1, bool>? release = null, DirectXBitmapAllocation? allocation = null)
        {
            owner = new(ownedBitmap, header, release, allocation);
        }
        private DirectXWriterFrameLease(Owner owner)
        {
            this.owner = owner;
        }
        public ColorFrameInfo Info => (Volatile.Read(ref owner) ?? throw new ObjectDisposedException(nameof(DirectXWriterFrameLease))).Info;
        public IColorFrame Retain()
        {
            var value = Volatile.Read(ref owner) ?? throw new ObjectDisposedException(nameof(DirectXWriterFrameLease));
            lock (value.Gate)
            {
                if (value.References == 0)
                {
                    throw new ObjectDisposedException(nameof(DirectXWriterFrameLease));
                }

                value.References++;
                return new DirectXWriterFrameLease(value);
            }
        }
        public void Dispose()
        {
            var value = Interlocked.Exchange(ref owner, null);
            if (value is null)
            {
                return;
            }

            lock (value.Gate)
            {
                if (--value.References == 0)
                {
                    if (value.Allocation is not null)
                    {
                        if (value.Quarantined)
                        {
                            value.Allocation.Isolate();
                        }
                        else
                        {
                            value.Allocation.Dispose();
                        }
                    }
                    else if (value.Release is not null)
                    {
                        value.Release(value.Bitmap, value.Quarantined);
                    }
                    else if (value.Quarantined)
                    {
                        NativeResourceIsolation.Retain([value.Bitmap]);
                    }
                    else
                    {
                        value.Bitmap.Dispose();
                    }
                }
            }
        }
        internal void Quarantine()
        {
            var value = owner ?? throw new ObjectDisposedException(nameof(DirectXWriterFrameLease));
            lock (value.Gate)
            {
                value.Quarantined = true;
            }
        }
        internal void Borrow(Action<ID2D1Bitmap1, ColorFrameInfo> callback)
        {
            using var held = (DirectXWriterFrameLease)Retain();
            var value = held.owner!;
            lock (value.Gate)
            {
                if (value.Info.PixelFormat != PixelFormat.Rgba32Float || value.Bitmap.PixelFormat.Format != Format.R32G32B32A32_Float || value.Bitmap.PixelFormat.AlphaMode != Vortice.DCommon.AlphaMode.Premultiplied
                    || value.Bitmap.PixelSize.Width != value.Info.Storage.Width || value.Bitmap.PixelSize.Height != value.Info.Storage.Height)
                {
                    throw new InvalidOperationException("Writer native bitmap differs from its issued storage.");
                }

                callback(value.Bitmap, value.Info);
            }
        }
    }

    internal static class DirectXWriterFrameAccess
    {
        internal static void BorrowWithRetirement(IColorFrame lease, Action<ID2D1Bitmap1, ColorFrameInfo, Action> callback)
        {
            ArgumentNullException.ThrowIfNull(lease);
            ArgumentNullException.ThrowIfNull(callback);
            var header = lease.Info;
            Forward(lease, 0);
            void Forward(IColorFrame current, int depth)
            {
                if (depth > 8 || !FrameBorrow.Matches(header, current.Info))
                {
                    throw new InvalidOperationException("Writer borrow identity changed.");
                }

                if (current is DirectXWriterFrameLease native)
                {
                    native.Borrow((bitmap, h) => callback(bitmap, h, native.Quarantine));
                }
                else if (current is IFrameLeaseBorrowForwarder forwarded)
                {
                    forwarded.Borrow(inner => Forward(inner, depth + 1));
                }
                else
                {
                    throw new InvalidOperationException("Writer requires an issued completed materialized frame.");
                }

                if (!FrameBorrow.Matches(header, current.Info))
                {
                    throw new InvalidOperationException("Writer frame changed during copy.");
                }
            }
        }
        internal static void Borrow(IColorFrame lease, Action<ID2D1Bitmap1, ColorFrameInfo> callback)
        {
            ArgumentNullException.ThrowIfNull(lease);
            ArgumentNullException.ThrowIfNull(callback);
            var header = lease.Info;
            Forward(lease, 0);
            void Forward(IColorFrame current, int depth)
            {
                if (depth > 8 || !FrameBorrow.Matches(header, current.Info))
                {
                    throw new InvalidOperationException("Writer CPU borrow identity changed.");
                }

                if (current is DirectXWriterFrameLease native)
                {
                    native.Borrow((bitmap, h) => callback(bitmap, h));
                }
                else if (current is IFrameLeaseBorrowForwarder forwarded)
                {
                    forwarded.Borrow(inner => Forward(inner, depth + 1));
                }
                else
                {
                    throw new InvalidOperationException("Writer requires an issued completed materialized frame.");
                }

                if (!FrameBorrow.Matches(header, current.Info))
                {
                    throw new InvalidOperationException("Writer frame changed during copy.");
                }
            }
        }
    }
}

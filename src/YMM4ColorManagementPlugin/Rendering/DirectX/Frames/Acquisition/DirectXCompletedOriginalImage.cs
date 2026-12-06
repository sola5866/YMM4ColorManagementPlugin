using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using SharpGen.Runtime;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition
{
    // 変換が完了した変更不可の入力面だけを保持する。フレームや配置の権限は持たない。
    internal sealed partial class DirectXCompletedOriginalImage : IDisposable
    {
        private sealed class Storage(ID2D1Bitmap1 bitmap, DirectXImageMemoryBudget.Hold memory, Action<Exception?> release,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context)
        {
            internal readonly object Gate = new(); internal int References = 1;
            // 変更不可の生成世代を借用する。
            // 最後の Storage 参照がなくなったときに、Release が変換側の保持参照を返す。
            internal readonly DirectXFrameIdentityOwner Identity = identity;
            internal readonly ID2D1DeviceContext Context = context;
            internal readonly ID2D1Bitmap1 Bitmap = bitmap; internal readonly DirectXImageMemoryBudget.Hold Memory = memory; internal readonly Action<Exception?> Release = release;
            // この完了済み世代に対応する一つの変更不可の配置を保持する。画像キャッシュとは別の情報。
            // フレームの権限は取り込みごとに独立して発行する。
            internal ID2D1Image? Placement;
            internal DirectXFrameIdentityOwner? PlacementOwner;
            internal ExecutionContextStamp PlacementContext;
            internal PlacementColor? ColorPlacement;
        }
        private Storage? storage;
        internal static Action<IDisposable>? BeforeStorageReturnForTests;
        private DirectXImageMemoryBudget.Hold? claim;
        internal object StorageIdentity => Current;
        internal DirectXImageMemoryBudget.Allocation Allocation => Current.Memory.Token;
        internal SourceRgbDescription Description
        {
            get;
        }
        internal int Width
        {
            get;
        }
        internal int Height
        {
            get;
        }
        internal Guid AcquisitionId
        {
            get;
        }
        internal IccRgbProfile? Profile { get; }

        internal bool IccApplied
        {
            get;
        }
        internal ExecutionContextStamp Context
        {
            get;
        }
        private Storage Current => Volatile.Read(ref storage) ?? throw new ObjectDisposedException(nameof(DirectXCompletedOriginalImage));
        internal ID2D1Bitmap1 BorrowBitmap() => Current.Bitmap;

        internal bool MatchesPreparedInput(DirectXFrameIdentityOwner consumer, ID2D1DeviceContext context,
            OriginalImageDescription original)
        {
            var held = Current;
            var expected = consumer.Stamp;
            // 標準のファクトリーはアイテム側と別のコンテキストを作る。
            // 完了済みビットマップは、同じ D2D デバイスと同じ D3D キューの範囲で受け渡せる。
            return !held.Memory.Token.Isolated && held.Identity.IsCurrent(held.Context) && consumer.IsCurrent(context)
                && held.Identity.NativeD2dDeviceIdentity == consumer.NativeD2dDeviceIdentity
                && Context.DeviceId == expected.DeviceId && Context.QueueId == expected.QueueId
                && !IccApplied && original.SourceColor.Kind != OriginalImageColorKind.EmbeddedIcc
                && original.AcquisitionId == AcquisitionId && original.Width == Width && original.Height == Height;
        }
        internal DirectXCompletedOriginalImage(ID2D1Bitmap1 bitmap, DirectXImageMemoryBudget.Hold memory, Action<Exception?> release,
            SourceRgbDescription description, OriginalImageDescription original, DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, IccRgbProfile? profile = null)
        {
            storage = new(bitmap, memory, release, identity, context);
            claim = memory;
            Description = description;
            Width = original.Width;
            Height = original.Height;
            AcquisitionId = original.AcquisitionId;
            Profile = profile;
            IccApplied = profile is null && original.SourceColor.Kind == OriginalImageColorKind.EmbeddedIcc;
            Context = identity.Stamp;
        }
        private DirectXCompletedOriginalImage(DirectXCompletedOriginalImage value, Storage held, DirectXImageMemoryBudget.Hold memory)
        {
            storage = held;
            claim = memory;
            Description = value.Description;
            Width = value.Width;
            Height = value.Height;
            AcquisitionId = value.AcquisitionId;
            Profile = value.Profile;
            IccApplied = value.IccApplied;
            Context = value.Context;
        }
        internal DirectXCompletedOriginalImage Retain()
        {
            var held = Current;
            lock (held.Gate)
            {
                _ = Current;
                var active = held.Memory.Token.RetainActive();
                held.References = checked(held.References + 1);
                return new(this, held, active);
            }
        }
        internal void Isolate()
        {
            Allocation.Isolate();
            NativeResourceIsolation.Retain([BorrowBitmap().QueryInterface<ID2D1Bitmap1>()]);
            Dispose();
        }
        public void Dispose()
        {
            var held = Interlocked.Exchange(ref storage, null);
            if (held is null)
            {
                return;
            }

            lock (held.Gate)
            {
                var memory = Interlocked.Exchange(ref claim, null)!;
                if (--held.References != 0)
                {
                    memory.Dispose();
                    return;
                }
                Exception? failure = held.Memory.Token.Isolated ? new InvalidOperationException("original-image-storage-isolated") : null;
                var errors = new List<Exception>();
                void ReturnNative(ComObject value)
                {
                    try
                    {
                        BeforeStorageReturnForTests?.Invoke(value);
                        value.Dispose();
                    }
                    catch (Exception error)
                    {
                        errors.Add(error);
                        held.Memory.Token.Isolate();
                        if (value.NativePointer != 0)
                        {
                            try
                            {
                                NativeResourceIsolation.Retain([value]);
                            }
                            catch (Exception isolation) { errors.Add(isolation); }
                        }
                    }
                }
                if (held.Placement is { } placement)
                {
                    held.Placement = null;
                    ReturnNative(placement);
                }
                ReturnNative(held.Bitmap);
                try
                {
                    memory.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0)
                {
                    failure = new AggregateException("Original storage return failed", errors);
                }

                try
                {
                    held.Release(failure);
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0)
                {
                    throw new AggregateException("Original storage return failed", errors);
                }
            }
        }
    }
}

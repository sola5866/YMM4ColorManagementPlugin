using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>一つのネイティブ動画バックエンドを扱います。CPU 側の利用期間はパイプラインが管理し、
    /// ネイティブ利用が完了するまで入力ソースが所有するストレージを保持します。閉じると新規作成を止め、
    /// 発行済みフレームは識別子とコンテキストを保持し続けます。</summary>
    internal sealed class DirectXVideoFrameFactory : IDisposable
    {
        private readonly object gate = new();
        private readonly ColorEncodingPlanCache sourcePlans = new();
        private readonly ID2D1DeviceContext context;
        private readonly DirectXFrameIdentityOwner identity;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int references = 1;
        private bool closed;
        public ExecutionContextStamp Context => identity.Stamp;
        public Task Completion => completion.Task;
        internal Action<DirectXCompletionMarker>? ConfigureMarkerForTests;

        internal static void RequireNativeContext(ID2D1DeviceContext borrowed, ExecutionContextStamp stamp)
        {
            using var context = borrowed.QueryInterface<ID2D1DeviceContext>();
            using var d2d = context.Device;
            using var d2d2 = d2d.QueryInterface<ID2D1Device2>();
            using var dxgi = d2d2.DxgiDevice;
            using var device = dxgi.QueryInterface<ID3D11Device1>();
            using var immediate = device.ImmediateContext;
            using var queue = immediate.QueryInterface<ID3D11DeviceContext>();
            if (!stamp.IsValid || stamp.ContextId != context.NativePointer.ToInt64() || stamp.DeviceId != device.NativePointer.ToInt64()
                || stamp.QueueId != queue.NativePointer.ToInt64())
            {
                throw new InvalidOperationException("Managed source context differs from the actual factory context.");
            }
        }

        public DirectXVideoFrameFactory(ID2D1DeviceContext borrowedContext) : this(borrowedContext, (IResourceMemoryHost?)null) { }

        /// <summary>この生成が借りたホストと GPU デバイスの予算を使います。</summary>
        public DirectXVideoFrameFactory(ID2D1DeviceContext borrowedContext, VideoFileSourceCreationContext creation)
            : this(borrowedContext, (creation ?? throw new ArgumentNullException(nameof(creation))).ResourceMemory) { }

        /// <summary>このデバイスの動画面を予約します。確保後に Commit、GPU 処理と保管領域の返却後に Dispose を呼びます。</summary>
        public VideoSourceGpuMemoryReservation ReserveGpuStorage(long textureBytes, long stagingBytes, string purpose)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(textureBytes);
            ArgumentOutOfRangeException.ThrowIfNegative(stagingBytes);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(checked(textureBytes + stagingBytes));
            ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                var claim = DirectXResourceMemory.Reserve(identity.MemoryBudget, textureBytes, stagingBytes, purpose)
                    ?? throw new NotSupportedException("The video source has no host GPU memory budget.");
                return new VideoSourceGpuMemoryReservation(claim);
            }
        }
        internal DirectXVideoFrameFactory(ID2D1DeviceContext borrowedContext, IResourceMemoryHost? resourceMemory)
        {
            ArgumentNullException.ThrowIfNull(borrowedContext);
            context = borrowedContext.QueryInterface<ID2D1DeviceContext>();
            try
            {
                identity = new(context, DirectXResourceMemory.For(context, host: resourceMemory));
            }
            catch { context.Dispose(); throw; }
        }

        /// <summary>成否にかかわらず ownedStorage の所有権を受け取ります。ストレージには対象ビットマップを
        /// 変更不可に保ち、破棄されるまでプールでの再使用を防ぐ責務があります。完了を確認できない場合は
        /// ストレージを恒久的に保持し、Completion を失敗させます。COM 参照だけでは再使用を防げません。</summary>
        public IColorFrame CreateFrame(VideoFileSourceUpdateContext update, ID2D1Bitmap1 bitmap,
            RgbColorDescription color, string provenance, IDisposable ownedStorage)
            => CreateFrameCore(update, bitmap, color, provenance, ownedStorage, null);
        internal IColorFrame CreateSourceFrame(VideoFileSourceUpdateContext update, RgbColorDescription color, IVideoRgbLease owned)
        {
            ID2D1Bitmap1 bitmap;
            try
            {
                bitmap = owned.Bitmap;
            }
            catch
            {
                owned.Dispose();
                throw;
            }

            return CreateFrameCore(update, bitmap, color, "source-video-rgb", owned, owned);
        }

        private IColorFrame CreateFrameCore(VideoFileSourceUpdateContext update, ID2D1Bitmap1 bitmap,
            RgbColorDescription color, string provenance, IDisposable ownedStorage, IVideoRgbLease? publication)
        {
            ArgumentNullException.ThrowIfNull(ownedStorage);
            Storage? storage = null;
            DirectXCompletionMarker? proof = null;
            DirectXTransformOutputLease? output = null;
            var errors = new List<Exception>();
            bool submitted = false, proven = false;
            lock (gate)
            {
                try
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    storage = new(this, ownedStorage, publication);
                    references = checked(references + 1);
                    ownedStorage = null!;
                    ArgumentNullException.ThrowIfNull(update);
                    ArgumentNullException.ThrowIfNull(bitmap);
                    ArgumentNullException.ThrowIfNull(color);
                    ArgumentException.ThrowIfNullOrWhiteSpace(provenance);
                    update.RequireCurrent();
                    if (!sourcePlans.MatchesRgb(color.Definitions, color.Encoding, color.Pixels, color.Semantics))
                    {
                        throw new InvalidDataException("source-rgb-description-mismatch");
                    }

                    if (update.Context != Context || !identity.IsCurrent(context))
                    {
                        throw new InvalidOperationException("video-factory-context-or-contract-mismatch");
                    }

                    // 公開側の画像は実際のデバイスと形式を照合する。キュー上の読取り可能性は数値検証の代わりにはならない。
                    var size = ValidateBitmapStorage(bitmap);
                    var pointer = bitmap.NativePointer;
                    bool IsCurrent() => publication!.Bitmap.NativePointer == pointer;
                    if (publication is not null && !IsCurrent())
                    {
                        throw new InvalidOperationException("video-producer-publication-stale");
                    }

                    var reuseCompletion = ConfigureMarkerForTests is null && publication is not null;
                    if (!reuseCompletion)
                    {
                        proof = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                        ConfigureMarkerForTests?.Invoke(proof);
                        submitted = true;
                        if (proof.Enqueue(Context) != CompositeFrameStatus.Success)
                        {
                            throw new InvalidOperationException("video-producer-query-enqueue", proof.Failure);
                        }

                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        CompositeFrameStatus status;
                        while ((status = proof.Poll(Context)) == CompositeFrameStatus.Busy)
                        {
                            if (timer.Elapsed > TimeSpan.FromSeconds(10))
                            {
                                throw new TimeoutException("video-producer-query-incomplete");
                            }

                            Thread.Yield();
                        }
                        if (status != CompositeFrameStatus.Success)
                        {
                            throw new InvalidOperationException("video-producer-query-failed", proof.Failure);
                        }

                        proven = true;
                    }
                    update.RequireCurrent();
                    var bounds = new FrameBounds(0, 0, size.Width, size.Height);
                    ColorFrameInfo Header(ResourceStamp resource) => new(color.Semantics, update.Frame, update.Binding, Context, resource,
                        FrameStage.SourceRgb, color.Pixels, PixelFormat.Rgba32Float, FrameStorageKind.MaterializedSurface, DrawPrecision.Float32, SurfaceFormat.R32G32B32A32Float,
                        true, false, false, bounds, bounds, bounds, bounds, size, provenance, pixelEncoding: color.Encoding,
                        color: color.Resolved is not null ? color :
                            RgbFrameDescriptionResolver.Freeze(color.Definitions, color.Encoding, color.Pixels, color.Semantics));
                    output = reuseCompletion
                        ? DirectXTransformOutputLease.CreateReadyOnVideoSourceQueue(identity, context, bitmap, Header, update.FrameUses, storage, IsCurrent)
                        : DirectXTransformOutputLease.Create(identity, context, bitmap, bitmap, Header, update.FrameUses, proof!, [], storage, null);
                    storage = null;
                    update.RequireCurrent();
                }
                catch (Exception error) { errors.Add(error); }
                Return(proof, errors);
                if (storage is not null)
                {
                    try
                    {
                        if (submitted && !proven)
                        {
                            storage.Isolate();
                        }
                        else
                        {
                            storage.Dispose();
                        }
                    }
                    catch (Exception error) { errors.Add(error); }
                }
                Return(ownedStorage, errors);
                if (errors.Count == 0)
                {
                    return output!;
                }

                Return(output, errors);
                Throw(errors);
                return null!;
            }
        }

        private StorageDimensions ValidateBitmapStorage(ID2D1Bitmap1 bitmap)
        {
            bitmap.GetDpi(out var dpiX, out var dpiY);
            var size = bitmap.PixelSize;
            var format = bitmap.PixelFormat;
            using var bitmapColor = bitmap.ColorContext;
            using var surface = bitmap.Surface;
            using var dxgi = surface.GetDevice<IDXGIDevice>();
            using var device = dxgi.QueryInterface<ID3D11Device1>();
            if (bitmap.NativePointer == 0 || dpiX != 96 || dpiY != 96 || (bitmap.Options & BitmapOptions.CannotDraw) != 0
                || size.Width <= 0 || size.Height <= 0 || format.Format != Format.R32G32B32A32_Float
                || format.AlphaMode != Vortice.DCommon.AlphaMode.Premultiplied || bitmapColor is not null
                || device.NativePointer.ToInt64() != Context.DeviceId)
            {
                throw new InvalidOperationException("video-factory-native-storage-mismatch");
            }
            return new(size.Width, size.Height);
        }
        private static void Return(IDisposable? value, List<Exception> errors)
        {
            try
            {
                value?.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
        }
        private static void Throw(List<Exception> errors)
        {
            if (errors.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            throw new AggregateException("video-frame-creation-fault", errors);
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                sourcePlans.Clear();
                Release();
            }
        }
        private void Release()
        {
            lock (gate)
            {
                if (--references != 0)
                {
                    return;
                }

                var errors = new List<Exception>();
                Return(identity, errors);
                Return(context, errors);
                if (errors.Count != 0)
                {
                    completion.TrySetException(new AggregateException(errors));
                    Throw(errors);
                }
                completion.TrySetResult();
            }
        }
        private sealed class Storage(DirectXVideoFrameFactory factory, IDisposable owned,
            IVideoRgbLease? publication) : IDirectXFrameNativeStorage, IDirectXFrameMemoryAccounting
        {
            private static readonly System.Collections.Concurrent.ConcurrentBag<Storage> isolated = [];
            private int stopped;
            public void Isolate()
            {
                if (Interlocked.Exchange(ref stopped, 1) != 0)
                {
                    return;
                }

                isolated.Add(this);
                factory.completion.TrySetException(new InvalidOperationException("video-storage-completion-unknown-retained"));
                publication?.Abandon();
            }

            public void NativeReturnFailed()
            {
                if (publication is not null)
                {
                    Isolate();
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref stopped, 1) != 0)
                {
                    return;
                }

                try
                {
                    // 描画の借用と完了証明を退役境界が回収した後に、入力プールへ読取り終了を返す。
                    owned.Dispose();
                    factory.Release();
                }
                catch (Exception error) { isolated.Add(this); factory.completion.TrySetException(error); throw; }
            }
        }
    }
}

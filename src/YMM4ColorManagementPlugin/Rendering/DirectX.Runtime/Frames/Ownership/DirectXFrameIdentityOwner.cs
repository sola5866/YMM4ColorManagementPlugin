using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc;
using SharpGen.Runtime;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership
{
    /// <summary>ネイティブ識別子を発行し、照合に必要な固定の参照を所有します。フレーム・プロジェクトの状態や GPU 完了は管理しません。</summary>
    internal sealed class DirectXFrameIdentityOwner : IDisposable, IColorSurfaceOwner
    {
        private static long nextOwner, nextGeneration, nextImage;
        private readonly object gate = new();
        private readonly ID2D1DeviceContext context;
        private ID3D11Device1? device;
        private ID3D11DeviceContext? queue;
        private ID3D11DeviceContext1? validationQueue;
        private ID2D1Multithread? encodingDrawingProtection;
        private bool? supportsFp16EncodingDrawing;
        private DirectXCanonicalCopyResources? idleCopy;
        private ColorEncodingKernelCache? encodingKernels;
        private DirectXIccColorContexts? iccContexts;

        internal ID2D1ColorContext BorrowIccContext(ID2D1DeviceContext actual, IccRgbProfile? profile, bool srgb = false)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed || retiring, this);
                if (context.NativePointer != actual.NativePointer)
                {
                    throw new InvalidOperationException("icc-context-owner-mismatch");
                }

                return (iccContexts ??= new(context)).Borrow(profile, srgb);
            }
        }

        internal int EncodingKernelCountForTests
        {
            get
            {
                lock (gate)
                {
                    return encodingKernels?.Count ?? 0;
                }
            }
        }
        internal int EncodingKernelCreationsForTests
        {
            get
            {
                lock (gate)
                {
                    return encodingKernels?.CreationCount ?? 0;
                }
            }
        }
        internal Action<string>? BeforeEncodingKernelCreateForTests;
        internal Action<string>? BeforeEncodingKernelBorrowForTests;
        internal Action<ComObject>? EncodingKernelReleaseForTests;
        internal ColorEncodingKernel AcquireEncodingKernel(ID3D11Device1 actual, long generation, ColorEncodingResources.PreparedExecution prepared,
            out IDisposable? nativeUse, Action<ComObject>? release = null)
        {
            nativeUse = null;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed || retiring, this);
                if (actual.NativePointer != device!.NativePointer || generation != Stamp.DeviceGeneration
                    || prepared.Key.Device != Stamp.DeviceId || prepared.Key.Generation != generation)
                {
                    throw new InvalidOperationException("color-kernel-owner-mismatch");
                }

                nativeUse = RetainUse();
                try
                {
                    return (encodingKernels ??= new(MemoryBudget, EncodingKernelReleaseForTests)).Acquire(actual, prepared, BeforeEncodingKernelCreateForTests, BeforeEncodingKernelBorrowForTests, release);
                }
                catch { nativeUse.Dispose(); nativeUse = null; throw; }
            }
        }
        // 通常のタイムライン合成、素材、Draw の経路では、独立した完了マーカーが最大十一個重なる。
        // 完了した資源一式だけを保持する。使用中のマーカーや完了不明の処理はここに入れない。
        private const int MaximumIdleMarkers = 11;
        private readonly Stack<Execution.Completion.DirectXCompletionResources> idleMarkers = new(MaximumIdleMarkers);
        internal long NativeD2dDeviceIdentity
        {
            get;
        }
        private static long chainsCreated;
        internal static long ChainsCreated => Interlocked.Read(ref chainsCreated);
        private readonly long owner = Interlocked.Increment(ref nextOwner);
        private long resourceGeneration;
        private bool closed;
        private bool retiring;
        private int activeUses;
        private readonly TaskCompletionSource retirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal static Action<DirectXFrameIdentityOwner, object, bool>? UseProbeForTests;
        // 使用中の資源数を数える。未使用キャッシュは含めない。使用枠が終わるのは、
        // 正常に返却したか、独立した隔離先への移管が成立したときだけ。
        // GPU の完了が分からない資源は再使用も破棄もできない。
        internal IDisposable RetainUse()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed || retiring, this);
                activeUses++;
                var use = new NativeUse(this);
                UseProbeForTests?.Invoke(this, use, true);
                return use;
            }
        }
        private sealed class NativeUse(DirectXFrameIdentityOwner owner) : IDisposable
        {
            private int returned;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref returned, 1) != 0)
                {
                    return;
                }

                lock (owner.gate)
                {
                    owner.activeUses--;
                    UseProbeForTests?.Invoke(owner, this, false);
                    owner.CompleteRetirement();
                }
            }
        }
        internal Task Retire()
        {
            lock (gate)
            {
                retiring = true;
                CompleteRetirement();
                return retirement.Task;
            }
        }
        private void CompleteRetirement()
        {
            if (!retiring || activeUses != 0 || retirement.Task.IsCompleted)
            {
                return;
            }

            try
            {
                Dispose();
                retirement.TrySetResult();
            }
            catch (Exception error) { retirement.TrySetException(error); }
        }
        internal ExecutionContextStamp Stamp
        {
            get;
        }
        internal IGpuResourceMemoryBudget? MemoryBudget
        {
            get;
        }
        internal DirectXFrameIdentityOwner(ID2D1DeviceContext borrowed, IGpuResourceMemoryBudget? memoryBudget = null)
        {
            MemoryBudget = memoryBudget;
            ArgumentNullException.ThrowIfNull(borrowed);
            context = borrowed.QueryInterface<ID2D1DeviceContext>();
            try
            {
                using var d2d = context.Device;
                using var d2d2 = d2d.QueryInterface<ID2D1Device2>();
                using var dxgi = d2d2.DxgiDevice;
                NativeD2dDeviceIdentity = d2d.NativePointer.ToInt64();
                device = dxgi.QueryInterface<ID3D11Device1>();
                queue = device.ImmediateContext.QueryInterface<ID3D11DeviceContext>();
                MemoryBudget = YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory.DirectXResourceMemory.For(device, this);
                Stamp = new(context.NativePointer.ToInt64(), device.NativePointer.ToInt64(), queue.NativePointer.ToInt64(), Interlocked.Increment(ref nextGeneration));
                Interlocked.Increment(ref chainsCreated);
            }
            catch (Exception primary) { try { Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
        }
        public bool IsCurrent(ID2D1DeviceContext borrowed)
        {
            lock (gate)
            {
                return !closed && borrowed.NativePointer != 0 && context.NativePointer == borrowed.NativePointer
                && device is { NativePointer: not 0 } && queue is { NativePointer: not 0 };
            }
        }
        internal void RequireHealthyDevice(ID2D1DeviceContext borrowed)
        {
            lock (gate)
            {
                if (!IsCurrent(borrowed))
                {
                    throw new InvalidOperationException("color-encoding-device-mismatch");
                }

                BeforeDeviceHealthForTests?.Invoke();
                if (device!.DeviceRemovedReason.Failure)
                {
                    throw new InvalidOperationException("color-encoding-device-removed");
                }
            }
        }
        internal static Action? BeforeDeviceHealthForTests;
        // 照合に使うコンテキスト、デバイス、キューの固定の参照を所有者が保持する。
        // 既知のファクトリーは、この参照を使って COM ラッパーを取り直さずに照合できる。
        // ファクトリーの出力とストレージの参照は、それぞれのファクトリーが所有する。
        internal void RequireNativeChain(ID3D11Device1 expectedDevice, ID2D1DeviceContext borrowed,
            ID3D11DeviceContext1? immediate = null)
        {
            lock (gate)
            {
                if (!IsCurrent(borrowed) || expectedDevice.NativePointer == 0 || expectedDevice.NativePointer != device!.NativePointer)
                {
                    throw new InvalidOperationException("color-encoding-device-mismatch");
                }

                if (device.DeviceRemovedReason.Failure)
                {
                    throw new InvalidOperationException("color-encoding-device-removed");
                }

                if (immediate is null)
                {
                    return;
                }
                // 同じ COM インターフェースのポインターを照合する。Context1 のポインターを QueueId の基底インターフェースと直接比較しない。
                validationQueue ??= queue!.QueryInterface<ID3D11DeviceContext1>();
                if (immediate.NativePointer == 0 || immediate.NativePointer != validationQueue.NativePointer
                    || immediate.ContextType != DeviceContextType.Immediate)
                {
                    throw new InvalidOperationException("color-encoding-device-mismatch");
                }
            }
        }
        internal DirectXFramePayload Issue(ID2D1Image image, ID2D1Image layout)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (image.NativePointer == 0 || layout.NativePointer == 0)
                {
                    throw new ObjectDisposedException(nameof(image));
                }

                return new(this, new(owner, checked(++resourceGeneration), Interlocked.Increment(ref nextImage), Interlocked.Increment(ref nextImage)), image, layout);
            }
        }
        internal ID2D1DeviceContext RetainContext(ID2D1DeviceContext borrowed)
        {
            lock (gate)
            {
                if (!IsCurrent(borrowed))
                {
                    throw new InvalidOperationException("Native context owner closed before independent acquisition.");
                }

                return context.QueryInterface<ID2D1DeviceContext>();
            }
        }
        internal ID2D1DeviceContext RetainContext()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                return context.QueryInterface<ID2D1DeviceContext>();
            }
        }
        internal void RetainQueue(ID2D1DeviceContext borrowed, out ID3D11Device1 retainedDevice, out ID3D11DeviceContext retainedQueue)
        {
            lock (gate)
            {
                if (!IsCurrent(borrowed))
                {
                    throw new InvalidOperationException("Native queue validation owner changed.");
                }

                retainedDevice = device!.QueryInterface<ID3D11Device1>();
                try
                {
                    retainedQueue = queue!.QueryInterface<ID3D11DeviceContext>();
                }
                catch (Exception primary) { try { retainedDevice.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
            }
        }
        internal ID3D11DeviceContext1 RetainEncodingQueue(ID2D1DeviceContext borrowed, out ID3D11Device1 retainedDevice)
        {
            lock (gate)
            {
                if (!IsCurrent(borrowed))
                {
                    throw new InvalidOperationException("Native encoding queue owner changed.");
                }

                validationQueue ??= queue!.QueryInterface<ID3D11DeviceContext1>();
                retainedDevice = device!.QueryInterface<ID3D11Device1>();
                try
                {
                    return validationQueue.QueryInterface<ID3D11DeviceContext1>();
                }
                catch (Exception primary)
                {
                    try { retainedDevice.Dispose(); }
                    catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                    throw;
                }
            }
        }
        internal ID2D1Multithread RetainEncodingDrawingProtection(ID2D1DeviceContext borrowed)
        {
            lock (gate)
            {
                if (!IsCurrent(borrowed))
                {
                    throw new InvalidOperationException("Native encoding drawing owner changed.");
                }

                if (encodingDrawingProtection is { } cached)
                {
                    return cached.QueryInterface<ID2D1Multithread>();
                }
            }

            // D2D の保護はコンテキストのファクトリーで決まる。初回の照会は所有者のロック外で行う。
            using var retainedContext = RetainContext(borrowed);
            using var factory = retainedContext.Factory;
            using var protection = factory.QueryInterface<ID2D1Multithread>();
            if (!protection.MultithreadProtected)
            {
                throw new InvalidOperationException("A protected native factory is required.");
            }

            lock (gate)
            {
                if (!IsCurrent(borrowed))
                {
                    throw new InvalidOperationException("Native encoding drawing owner changed.");
                }

                encodingDrawingProtection ??= protection.QueryInterface<ID2D1Multithread>();
                return encodingDrawingProtection.QueryInterface<ID2D1Multithread>();
            }
        }
        internal bool SupportsFp16EncodingDrawing(ID2D1DeviceContext borrowed)
        {
            lock (gate)
            {
                if (!IsCurrent(borrowed))
                {
                    throw new InvalidOperationException("Encoding drawing support requires its current native device.");
                }

                if (supportsFp16EncodingDrawing is null)
                {
                    const Vortice.DXGI.Format format = Vortice.DXGI.Format.R16G16B16A16_Float;
                    const FormatSupport2 typedAccess = FormatSupport2.UnorderedAccessViewTypedLoad | FormatSupport2.UnorderedAccessViewTypedStore;
                    supportsFp16EncodingDrawing = (device!.CheckFeatureFormatSupport2(format) & typedAccess) == typedAccess
                        && (device.CheckFormatSupport(format) & FormatSupport.RenderTarget) != 0;
                }

                return supportsFp16EncodingDrawing.Value;
            }
        }
        internal DirectXCanonicalCopyResources AcquireCanonicalCopy(ID2D1DeviceContext borrowed)
        {
            lock (gate)
            {
                if (!IsCurrent(borrowed))
                {
                    throw new InvalidOperationException("Canonical copy owner closed.");
                }

                var result = idleCopy;
                idleCopy = null;
                return result ?? new DirectXCanonicalCopyResources(this, borrowed);
            }
        }
        internal void ReturnCanonicalCopy(DirectXCanonicalCopyResources resources)
        {
            lock (gate)
            {
                if (!closed && idleCopy is null)
                {
                    idleCopy = resources;
                    return;
                }
            }
            resources.Dispose();
        }
        internal Execution.Completion.DirectXCompletionResources AcquireCompletionResources(ID2D1DeviceContext borrowed)
        {
            lock (gate)
            {
                if (!IsCurrent(borrowed))
                {
                    throw new InvalidOperationException("Native query resource owner closed.");
                }

                if (idleMarkers.TryPop(out var cached))
                {
                    Execution.Completion.DirectXCompletionResources.RecordReuse();
                    return cached;
                }
                var value = new Execution.Completion.DirectXCompletionResources();
                try
                {
                    value.Initialize(this, borrowed);
                    return value;
                }
                catch (Exception primary) { try { value.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
            }
        }
        internal void ReturnCompletionResources(Execution.Completion.DirectXCompletionResources resources)
        {
            lock (gate)
            {
                if (!closed && idleMarkers.Count < MaximumIdleMarkers)
                {
                    idleMarkers.Push(resources);
                    return;
                }
            }
            resources.Dispose();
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
                var failures = new List<Exception>();
                while (idleMarkers.TryPop(out var retired))
                {
                    try
                    {
                        retired.Dispose();
                    }
                    catch (Exception e) { failures.Add(e); }
                }

                foreach (var value in new IDisposable?[] { iccContexts, encodingKernels, idleCopy, encodingDrawingProtection, validationQueue, queue, device, context })
                {
                    try
                    {
                        value?.Dispose();
                    }
                    catch (Exception e) { failures.Add(e); }
                }

                iccContexts = null;
                encodingKernels = null;
                idleCopy = null;
                if (failures.Count != 0)
                {
                    var live = new ComObject?[] { encodingDrawingProtection, validationQueue, queue, device, context }.OfType<ComObject>().Where(x => x.NativePointer != 0).ToArray();
                    if (live.Length != 0)
                    {
                        Execution.Retirement.NativeResourceIsolation.Retain(live);
                    }

                    throw new AggregateException("Native identity chain cleanup failed.", failures);
                }
                encodingDrawingProtection = null;
                validationQueue = null;
                queue = null;
                device = null;
            }
        }
    }

    /// <summary>独立した二つのネイティブ参照に対応する、不透明な資源識別子を保持します。</summary>
    internal sealed class DirectXFramePayload : IDisposable
    {
        private readonly object gate = new();
        private int closed;
        private readonly IDisposable nativeUse;
        internal DirectXFrameIdentityOwner Owner
        {
            get;
        }
        internal ResourceStamp Resource
        {
            get;
        }
        internal ID2D1Image Image
        {
            get;
        }
        internal ID2D1Image Layout
        {
            get;
        }
        internal DirectXFramePayload(DirectXFrameIdentityOwner owner, ResourceStamp resource, ID2D1Image image, ID2D1Image layout)
        {
            Owner = owner;
            Resource = resource;
            nativeUse = owner.RetainUse();
            try
            {
                Image = image.QueryInterface<ID2D1Image>();
            }
            catch { nativeUse.Dispose(); throw; }
            try
            {
                Layout = layout.QueryInterface<ID2D1Image>();
            }
            catch (Exception failure)
            {
                try
                {
                    Image.Dispose();
                    nativeUse.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }
        internal bool IsCurrent(ID2D1DeviceContext context)
        {
            lock (gate)
            {
                return closed == 0 && Owner.IsCurrent(context) && Image.NativePointer != 0 && Layout.NativePointer != 0;
            }
        }
        internal void RetainNative(ID2D1DeviceContext context, out ID2D1Image? image, out ID2D1Image? layout)
        {
            image = null;
            layout = null;
            lock (gate)
            {
                if (!IsCurrent(context))
                {
                    throw new InvalidOperationException("Native payload closed before independent acquisition.");
                }

                image = Image.QueryInterface<ID2D1Image>();
                layout = Layout.QueryInterface<ID2D1Image>();
            }
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (closed != 0)
                {
                    return;
                }

                closed = 1;
                var errors = new List<Exception>();
                try
                {
                    Image.Dispose();
                }
                catch (Exception failure) { errors.Add(failure); }
                try
                {
                    Layout.Dispose();
                }
                catch (Exception failure) { errors.Add(failure); }
                if (errors.Count != 0)
                {
                    throw new AggregateException("Native payload reference cleanup failed.", errors);
                }

                nativeUse.Dispose();
            }
        }
        internal void Isolate()
        {
            lock (gate)
            {
                if (closed != 0)
                {
                    return;
                }

                Execution.Retirement.NativeResourceIsolation.Retain([Image, Layout]);
                closed = 1;
                nativeUse.Dispose();
            }
        }
    }
}

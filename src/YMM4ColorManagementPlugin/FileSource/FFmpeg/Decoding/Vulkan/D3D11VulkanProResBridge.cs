using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using AVBufferRef = FFmpeg.AutoGen.AVBufferRef;
using AVHWDeviceContext = FFmpeg.AutoGen.AVHWDeviceContext;
using AvApi = FFmpeg.AutoGen.ffmpeg;
using Barrier = YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan.VulkanProResInterop.Barrier;
using Microsoft.Win32.SafeHandles;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Shaders;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using static YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan.VulkanProResInterop;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.D3D11
{
    // Vulkan と D3D11 が同じ GPU の 16 bit 整数面を共有する。FFmpeg の復号面から左詰めへ変換せずコピーする。
    internal sealed unsafe class D3D11VulkanProResBridge : IDisposable
    {
        private const int PlaneCount = 3;
        private readonly nint device;
        private readonly nint allocator;
        private readonly uint family;
        private readonly int width, height;
        private readonly nint queue;
        private readonly ulong commandPool, completion;
        private readonly nint command;
        private readonly Plane?[] planes = new Plane?[PlaneCount];
        private D3D11SourceRgbConstantBuffer? constants;
        private D3D11ColorEncodingDispatch.Resources? workspace;
        private bool viewsValidated;
        private readonly ID3D11ShaderResourceView[] views = new ID3D11ShaderResourceView[PlaneCount];
        private readonly ID3D11DeviceChild[] resources = new ID3D11DeviceChild[PlaneCount * 2];
        private readonly InputMemoryShare? memory;
        private AVBufferRef* retainedDevice;
        private FfmpegVulkanFrame? pendingFrame;
        private int acquired;
        private bool handoffIncomplete;
        internal static Action<bool>? SharedPlanesAcquiredForTests;
        internal static Action<string, int>? PlaneOperationForTests;
        internal static Func<int, int?>? AcquireResultForTests;
        internal static Func<int, int?>? ReleaseResultForTests;
        private int disposed;
        internal static Action? AfterCopySubmittedForTests;
        internal static Func<int>? WaitForFenceForTests;

        internal D3D11VulkanProResBridge(ID3D11Device consumer, long expectedLuid, FfmpegVulkanFrame source,
            InputMemoryHost? memoryHost)
        {
            var frames = source.FramesContext;
            var decoder = (DecoderDevice*)frames->device_ctx->hwctx;
            width = source.Frame->width;
            height = source.Frame->height;
            const FormatSupport required = FormatSupport.Texture2D | FormatSupport.ShaderLoad | FormatSupport.RenderTarget;
            if (!CanShare(decoder, expectedLuid, width, height)
                || (consumer.CheckFormatSupport(Format.R16_UInt) & required) != required
                || (consumer.CheckFeatureFormatSupport2(Format.R16_UInt) & FormatSupport2.Shareable) == 0)
            {
                throw new NotSupportedException("The Vulkan decoder and D3D11 device cannot share ProRes textures.");
            }

            ValidateSource(source, decoder->GraphicsFamily);
            device = decoder->Device;
            allocator = decoder->Allocator;
            family = decoder->GraphicsFamily;
            retainedDevice = AvApi.av_buffer_ref(frames->device_ref);
            if (retainedDevice is null)
            {
                throw new OutOfMemoryException("Could not retain the FFmpeg Vulkan device.");
            }

            try
            {
                nint vkQueue;
                vkGetDeviceQueue(device, family, 0, &vkQueue);
                queue = vkQueue;
                if (queue == 0)
                {
                    throw new NotSupportedException("The Vulkan transfer queue is unavailable.");
                }

                var poolInfo = new CommandPool { Type = 39, QueueFamily = family };
                ulong pool;
                Check(vkCreateCommandPool(device, &poolInfo, allocator, &pool), "vkCreateCommandPool");
                commandPool = pool;
                var commandInfo = new CommandAllocation { Type = 40, Pool = pool, Count = 1 };
                nint buffer;
                Check(vkAllocateCommandBuffers(device, &commandInfo, &buffer), "vkAllocateCommandBuffers");
                command = buffer;
                var fenceInfo = new CreateFlags { Type = 8 };
                ulong localFence;
                Check(vkCreateFence(device, &fenceInfo, allocator, &localFence), "vkCreateFence");
                completion = localFence;
                var chromaWidth = (width + 1) / 2;
                memory = InputMemoryShare.Own(InputResourceMemory.Reserve(
                    memoryHost is null ? null : InputResourceMemory.For(consumer, host: memoryHost),
                    checked((long)(width + chromaWidth * 2) * height * 2), 0, "video-vulkan-prores-shared-planes"));
                for (var i = 0; i < PlaneCount; i++)
                {
                    var plane = new Plane(this, consumer, i, i == 0 ? width : chromaWidth, height);
                    planes[i] = plane;
                    views[i] = plane.View!;
                    resources[2 * i] = plane.Texture!;
                    resources[2 * i + 1] = plane.View!;
                }

                memory?.Commit();
            }
            catch (Exception error)
            {
                if (error is VulkanOperationException { DeviceLost: true })
                {
                    InvalidateDevice();
                }
                Dispose();
                throw;
            }
        }

        internal bool HandoffIncomplete => pendingFrame is not null || handoffIncomplete;

        internal bool Matches(FfmpegVulkanFrame frame) =>
            frame.Frame->width == width && frame.Frame->height == height
            && ((DecoderDevice*)frame.FramesContext->device_ctx->hwctx)->Device == device;

        internal void Convert(D3D11DeviceSubmissionOwner owner, FfmpegVulkanFrame source, SourceRgbReconstructionPlan plan,
            D3D11ColorEncodingDispatch.ValidatedOutput output, TimeSpan timeout, Action<D3D11SubmissionState> observe,
            Func<D3D11PendingCanonicalCompletion, bool>? enqueuePublication, Action<Task>? trackCleanup,
            CancellationToken cancellationToken)
        {
            var construction = plan.IntegerConstruction;
            if (!Matches(source) || !FfmpegVulkanFrame.Supports(source.Frame)
                || plan.Source.Width != width || plan.Source.Height != height
                || plan.StorageInterpretation != StorageInterpretationPolicy.PlanarYuv422Unsigned10In16Le)
            {
                throw new NotSupportedException("The Vulkan ProRes frame does not match the integer construction.");
            }

            if (!viewsValidated)
            {
                D3D11SourceRgbBindings.ValidateSeparatePlaneViews(owner.Device, construction, views, resources);
                viewsValidated = true;
            }

            var bytecode = D3D11VideoInputShaderBytecode.Get(D3D11SourceRgbBindings.GetShaderKey(construction));
            var validatePixels = D3D11DecodedInputToSourceRgbShader.PixelValidationEnabled;
            var options = D3D11SourceRgbReconstructionOptions.Create(plan).WithPixelValidation(validatePixels);
            var constantBuffer = constants ??= new(owner.Device, owner.Capacity);
            if (workspace is null || !workspace.Matches(owner.Device, output.Texture, bytecode, externalOutput: true,
                validatePixels: validatePixels))
            {
                workspace?.Dispose();
                workspace = null;
                workspace = new(owner.Device, output.Texture, bytecode, owner.Capacity, output.View, validatePixels);
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                CopyAndWait(source, timeout, cancellationToken);
            }
            catch (VulkanOperationException error) when (error.DeviceLost)
            {
                InvalidateDevice();
                throw;
            }
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                D3D11ColorEncodingDispatch.Execute(owner, width, height, output.Texture, bytecode, views, resources, timeout,
                    observe, constantBuffer.Buffer, context => constantBuffer.Update(context, in options),
                    reusable: workspace, physicalMemory: [memory, constantBuffer.Memory], validatePixels: validatePixels,
                    outputView: output.View, validatedOutput: output, trackCleanup: trackCleanup,
                    prepareCompletion: enqueuePublication is null ? null : pending => () =>
                    {
                        // ExecuteCommandList と完了マーカーの投入後。出力の追跡は公開側に引き継ぐ。
                        ReleasePlanes();
                        return enqueuePublication(pending);
                    });
            }
            finally
            {
                // 同期完了、公開前の取消、コマンド記録失敗でも取得分だけを返す。
                ReleasePlanes();
            }
        }

        private nint Load(string name)
        {
            var address = vkGetDeviceProcAddr(device, name);
            return address != 0 ? address : throw new NotSupportedException($"{name} is unavailable on the Vulkan device.");
        }

        internal ID3D11Texture2D GetSharedPlaneForTests(int index) => planes[index]!.Texture!;

        private static void ValidateSource(FfmpegVulkanFrame source, uint queueFamily)
        {
            var context = source.FramesContext;
            var configuration = (Frames*)context->hwctx;
            var frame = (Frame*)source.Frame->data[0];
            ValidateFrameConfiguration(configuration, frame);
            configuration->Lock(context, frame);
            try
            {
                for (var index = 0; index < PlaneCount; index++)
                {
                    ValidatePlane(configuration, frame, index, queueFamily);
                }
            }
            finally
            {
                configuration->Unlock(context, frame);
            }
        }

        private static void ValidateFrameConfiguration(Frames* configuration, Frame* frame)
        {
            if (configuration is null || configuration->Tiling is not (0 or 1) || configuration->LayerCount != 1 || (configuration->Usage & 1) == 0
                || configuration->Lock == null || configuration->Unlock == null || frame->Images[PlaneCount] != 0)
            {
                throw new NotSupportedException("The Vulkan decoder did not allocate three transferable ProRes planes.");
            }
        }

        private static void ValidatePlane(Frames* configuration, Frame* frame, int index, uint queueFamily)
        {
            if (frame->Images[index] == 0 || frame->Layouts[index] == 0 || frame->Semaphores[index] == 0 || configuration->Formats[index] != R16Unorm
                || (frame->QueueFamilies[index] != QueueIgnored && frame->QueueFamilies[index] != queueFamily)
                || (index > 0 && frame->Semaphores[index] == frame->Semaphores[0])
                || (index == 2 && frame->Semaphores[index] == frame->Semaphores[1]))
            {
                throw new NotSupportedException("The Vulkan ProRes plane format or queue ownership is unsupported.");
            }
        }

        internal void CopyAndWait(FfmpegVulkanFrame source, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (HandoffIncomplete || disposed != 0 || !Matches(source))
            {
                throw new InvalidOperationException("The Vulkan shared planes are unavailable.");
            }
            var started = Stopwatch.GetTimestamp();
            var milliseconds = RemainingMilliseconds(started, timeout);
            var context = source.FramesContext;
            var configuration = (Frames*)context->hwctx;
            var frame = (Frame*)source.Frame->data[0];
            ValidateFrameConfiguration(configuration, frame);

            var fence = completion;
            Check(vkResetFences(device, 1, &fence), "vkResetFences");
            Check(vkResetCommandPool(device, commandPool, 0), "vkResetCommandPool");
            var begin = new Begin { Type = 42, Flags = 1 };
            var recording = Stopwatch.GetTimestamp();
            Check(vkBeginCommandBuffer(command, &begin), "vkBeginCommandBuffer");
            var waits = stackalloc ulong[PlaneCount];
            var stages = stackalloc uint[PlaneCount];
            var waitValues = stackalloc ulong[PlaneCount];
            var signalValues = stackalloc ulong[PlaneCount];
            var memories = stackalloc ulong[PlaneCount];
            var acquireKeys = stackalloc ulong[PlaneCount];
            var releaseKeys = stackalloc ulong[PlaneCount];
            var timeouts = stackalloc uint[PlaneCount];
            long recorded, locking, locked, submitting, submitted;
            configuration->Lock(context, frame);
            try
            {
                for (var i = 0; i < PlaneCount; i++)
                {
                    ValidatePlane(configuration, frame, i, family);

                    RecordPlane(frame, i, planes[i]!);
                    waits[i] = frame->Semaphores[i];
                    memories[i] = planes[i]!.Memory;
                    acquireKeys[i] = 0;
                    releaseKeys[i] = 1;
                    timeouts[i] = milliseconds;
                    stages[i] = Transfer;
                    waitValues[i] = frame->Values[i];
                    signalValues[i] = checked(waitValues[i] + 1);
                }

                Check(vkEndCommandBuffer(command), "vkEndCommandBuffer");
                recorded = Stopwatch.GetTimestamp();
                var keyed = new KeyedMutex
                {
                    Type = 1000075000,
                    AcquireCount = PlaneCount,
                    AcquireMemory = memories,
                    AcquireKeys = acquireKeys,
                    AcquireTimeouts = timeouts,
                    ReleaseCount = PlaneCount,
                    ReleaseMemory = memories,
                    ReleaseKeys = releaseKeys,
                };
                var timeline = new Timeline
                {
                    Type = 1000207003,
                    Next = &keyed,
                    WaitCount = PlaneCount,
                    WaitValues = waitValues,
                    SignalCount = PlaneCount,
                    SignalValues = signalValues,
                };
                var buffer = command;
                var submit = new Submission
                {
                    Type = 4,
                    Next = &timeline,
                    WaitCount = PlaneCount,
                    WaitSemaphores = waits,
                    WaitStages = stages,
                    CommandCount = 1,
                    Commands = &buffer,
                    SignalCount = PlaneCount,
                    SignalSemaphores = waits,
                };
                var decoder = (DecoderDevice*)context->device_ctx->hwctx;
                var held = FfmpegVulkanFrame.Retain(source.Frame);
                try
                {
                    locking = Stopwatch.GetTimestamp();
                    decoder->LockQueue(context->device_ctx, family, 0);
                    try
                    {
                        locked = Stopwatch.GetTimestamp();
                        cancellationToken.ThrowIfCancellationRequested();
                        submitting = Stopwatch.GetTimestamp();
                        var result = vkQueueSubmit(queue, 1, &submit, fence);
                        submitted = Stopwatch.GetTimestamp();
                        // VK_ERROR_DEVICE_LOST でも投入物の寿命は成功時と同じ扱いになる。
                        if (result is 0 or -4)
                        {
                            pendingFrame = held;
                            handoffIncomplete = true;
                            held = null!;
                        }
                        Check(result, "vkQueueSubmit");
                    }
                    finally { decoder->UnlockQueue(context->device_ctx, family, 0); }
                }
                finally { held?.Dispose(); }

                for (var i = 0; i < PlaneCount; i++)
                {
                    frame->Values[i] = signalValues[i];
                }
            }
            finally { configuration->Unlock(context, frame); }

            AfterCopySubmittedForTests?.Invoke();
            var waiting = Stopwatch.GetTimestamp();
            var remaining = timeout - Stopwatch.GetElapsedTime(started, waiting);
            var waitResult = WaitForFenceForTests?.Invoke()
                ?? vkWaitForFences(device, 1, &fence, 1, checked((ulong)Math.Max(0, remaining.Ticks) * 100));
            if (waitResult == 2) // VK_TIMEOUT
            {
                var ended = Stopwatch.GetTimestamp();
                var timestamp = DateTimeOffset.Now;
                // 診断の照会時間は待ち時間に含めない。未完了フレームの参照は破棄側が回収する。
                var counters = ReadSemaphoreCounters(waits, waitValues, signalValues);
                var details = System.Text.Json.JsonSerializer.Serialize(new
                {
                    timestamp,
                    threadId = Environment.CurrentManagedThreadId,
                    budgetMs = timeout.TotalMilliseconds,
                    preparationMs = Stopwatch.GetElapsedTime(started, recording).TotalMilliseconds,
                    recordMs = Stopwatch.GetElapsedTime(recording, recorded).TotalMilliseconds,
                    queueLockMs = Stopwatch.GetElapsedTime(locking, locked).TotalMilliseconds,
                    submitMs = Stopwatch.GetElapsedTime(submitting, submitted).TotalMilliseconds,
                    beforeWaitMs = Stopwatch.GetElapsedTime(started, waiting).TotalMilliseconds,
                    remainingMs = Math.Max(0, remaining.TotalMilliseconds),
                    waitMs = Stopwatch.GetElapsedTime(waiting, ended).TotalMilliseconds,
                    totalMs = Stopwatch.GetElapsedTime(started, ended).TotalMilliseconds,
                    semaphores = counters,
                });
                throw new VulkanOperationException("vkWaitForFences", waitResult, details);
            }
            Check(waitResult, "vkWaitForFences");
            RetireFrame();
            try
            {
                // 投入後の取消でもキー1を回収し、次の要求でキー0から再開できるようにする。
                while (acquired < PlaneCount)
                {
                    var index = acquired;
                    planes[index]!.Acquire(index, RemainingMilliseconds(started, timeout));
                    acquired++;
                    PlaneOperationForTests?.Invoke("acquired", index);
                }
                SharedPlanesAcquiredForTests?.Invoke(planes[0]!.UsedByD3D);
            }
            catch
            {
                ReleasePlanes();
                throw;
            }
        }

        private object[] ReadSemaphoreCounters(ulong* waits, ulong* waitValues, ulong* signalValues)
        {
            // タイムアウト直後のスナップショット。照会できない場合も元の VK_TIMEOUT を報告する。
            var read = (delegate* unmanaged[Stdcall]<nint, ulong, ulong*, int>)vkGetDeviceProcAddr(device, "vkGetSemaphoreCounterValue");
            var counters = new object[PlaneCount];
            for (var i = 0; i < PlaneCount; i++)
            {
                ulong value = 0;
                int? result = read == null ? null : read(device, waits[i], &value);
                counters[i] = new
                {
                    waitValue = waitValues[i],
                    signalValue = signalValues[i],
                    counterValue = result == 0 ? value : (ulong?)null,
                    result,
                };
            }
            return counters;
        }

        private static uint RemainingMilliseconds(long started, TimeSpan timeout)
        {
            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException("The Vulkan shared-plane deadline expired.");
            }
            return checked((uint)Math.Ceiling(remaining.TotalMilliseconds));
        }

        internal void ReleasePlanes()
        {
            var complete = acquired == PlaneCount;
            Exception? failure = null;
            while (acquired > 0)
            {
                var index = --acquired;
                try
                {
                    planes[index]!.Release(index);
                    PlaneOperationForTests?.Invoke("released", index);
                }
                catch (Exception error) { failure ??= error; }
            }
            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
            if (complete)
            {
                handoffIncomplete = false;
            }
        }

        private void RecordPlane(Frame* frame, int index, Plane destination)
        {
            var source = frame->Images[index];
            var layout = frame->Layouts[index];
            var access = frame->Access[index];
            var barriers = stackalloc Barrier[2];
            barriers[0] = MakeBarrier(source, layout, TransferSource, access, ReadTransfer, QueueIgnored, QueueIgnored);
            // D3D11 がまだアクセスしていない面は、全面上書き時に初めて所有する。
            barriers[1] = destination.UsedByD3D
                ? MakeBarrier(destination.Image, General, TransferDestination, 0, WriteTransfer, QueueExternal, family)
                : MakeBarrier(destination.Image, 0, TransferDestination, 0, WriteTransfer, QueueIgnored, QueueIgnored);
            vkCmdPipelineBarrier(command, AllCommands, Transfer, 0, 0, null, 0, null, 2, barriers);
            var region = new CopyRegion { SrcAspect = 1, SrcLayers = 1, DstAspect = 1, DstLayers = 1, Extent = destination.Extent };
            vkCmdCopyImage(command, source, TransferSource, destination.Image, TransferDestination, 1, &region);
            barriers[0] = MakeBarrier(source, TransferSource, layout, ReadTransfer, access, QueueIgnored, QueueIgnored);
            barriers[1] = MakeBarrier(destination.Image, TransferDestination, General, WriteTransfer, 0, family, QueueExternal);
            vkCmdPipelineBarrier(command, Transfer, AllCommands, 0, 0, null, 0, null, 2, barriers);
        }

        private static Barrier MakeBarrier(ulong image, int oldLayout, int newLayout, uint sourceAccess, uint targetAccess,
            uint sourceFamily, uint targetFamily) => new()
            {
                Type = 45,
                Image = image,
                OldLayout = oldLayout,
                NewLayout = newLayout,
                SrcAccess = sourceAccess,
                DstAccess = targetAccess,
                SrcFamily = sourceFamily,
                DstFamily = targetFamily,
                Aspect = 1,
                LevelCount = 1,
                LayerCount = 1,
            };

        private void RetireFrame()
        {
            pendingFrame?.Dispose();
            pendingFrame = null;
        }

        public void Dispose() => DisposeAndTrack(null);

        internal void DisposeAndTrack(Action<Task>? trackCleanup)
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }
            if (pendingFrame is not null)
            {
                // 完了を確認できないフレームと共有面は待機側に移し、UI のタイムアウトで解放しない。
                var retirement = Task.Run(DisposeAfterCopy);
                trackCleanup?.Invoke(retirement);
                return;
            }

            ReleaseResources();
        }

        private void InvalidateDevice() =>
            FfmpegVulkanProResDecoder.Invalidate((AVHWDeviceContext*)retainedDevice->data);

        private void DisposeAfterCopy()
        {
            var fence = completion;
            var result = vkWaitForFences(device, 1, &fence, 1, ulong.MaxValue);
            if (result == -4)
            {
                InvalidateDevice();
            }
            if (result is 0 or -4) // VK_SUCCESS / VK_ERROR_DEVICE_LOST
            {
                RetireFrame();
                ReleaseResources();
                return;
            }
            memory?.Isolate();
            Check(result, "vkWaitForFences (retirement)");
        }

        private void ReleaseResources()
        {
            if (commandPool != 0)
            {
                vkDestroyCommandPool(device, commandPool, allocator);
            }

            if (completion != 0)
            {
                vkDestroyFence(device, completion, allocator);
            }

            for (var i = PlaneCount - 1; i >= 0; i--)
            {
                planes[i]?.Dispose();
            }

            memory?.Dispose();
            var reference = retainedDevice;
            retainedDevice = null;
            AvApi.av_buffer_unref(&reference);
            constants?.Dispose();
            workspace?.Dispose();
        }

        private sealed class Plane : IDisposable
        {
            private readonly D3D11VulkanProResBridge owner;
            private readonly IDXGIKeyedMutex? mutex;
            internal ulong Memory { get; }
            internal bool UsedByD3D { get; private set; }
            internal ID3D11Texture2D? Texture
            {
                get;
            }
            internal ID3D11ShaderResourceView? View
            {
                get;
            }
            internal ulong Image
            {
                get;
            }
            internal Extent Extent
            {
                get;
            }

            internal Plane(D3D11VulkanProResBridge owner, ID3D11Device consumer, int index, int width, int height)
            {
                this.owner = owner;
                Extent = new((uint)width, (uint)height);
                var device = owner.device;
                try
                {
                    Texture = consumer.CreateTexture2D(new Texture2DDescription(Format.R16_UInt, width, height, mipLevels: 1,
                        bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget, miscFlags:
                        ResourceOptionFlags.SharedNTHandle | ResourceOptionFlags.SharedKeyedMutex));
                    View = consumer.CreateShaderResourceView(Texture);
                    mutex = Texture.QueryInterface<IDXGIKeyedMutex>();
                    using var dxgi = Texture.QueryInterface<IDXGIResource1>();
                    using var shared = new SafeFileHandle(dxgi.CreateSharedHandle(null,
                        Vortice.DXGI.SharedResourceFlags.Read | Vortice.DXGI.SharedResourceFlags.Write, null!), ownsHandle: true);
                    PlaneOperationForTests?.Invoke("handle", index);
                    var handle = shared.DangerousGetHandle();
                    var external = new ExternalType { Type = 1000072001, HandleType = D3D11Texture };
                    var imageInfo = new ImageCreate
                    {
                        Type = 14,
                        Next = &external,
                        Kind = 1,
                        Format = R16Uint,
                        Size = Extent,
                        MipLevels = 1,
                        ArrayLayers = 1,
                        Samples = 1,
                        Usage = ImageUsage,
                    };
                    ulong image;
                    Check(vkCreateImage(device, &imageInfo, owner.allocator, &image), "vkCreateImage");
                    Image = image;

                    MemoryRequirements requirements;
                    vkGetImageMemoryRequirements(device, image, &requirements);
                    var handleProperties = new HandleProperties { Type = 1000073002 };
                    var getMemoryProperties = (delegate* unmanaged<nint, uint, nint, HandleProperties*, int>)
                        owner.Load("vkGetMemoryWin32HandlePropertiesKHR");
                    Check(getMemoryProperties(device, D3D11Texture, handle, &handleProperties), "vkGetMemoryWin32HandlePropertiesKHR");
                    var types = requirements.MemoryTypes & handleProperties.MemoryTypes;
                    if (types == 0)
                    {
                        throw new NotSupportedException("No Vulkan memory type can import the D3D11 ProRes texture.");
                    }

                    var dedicated = new Dedicated { Type = 1000127001, Image = image };
                    var import = new HandleImport { Type = 1000073000, Next = &dedicated, HandleType = D3D11Texture, Handle = handle };
                    var allocation = new Allocation
                    {
                        Type = 5,
                        Next = &import,
                        Size = requirements.Size,
                        MemoryType = (uint)BitOperations.TrailingZeroCount(types),
                    };
                    ulong allocationMemory;
                    Check(vkAllocateMemory(device, &allocation, owner.allocator, &allocationMemory), "vkAllocateMemory (D3D11 texture)");
                    Memory = allocationMemory;
                    PlaneOperationForTests?.Invoke("bind", index);
                    Check(vkBindImageMemory(device, image, Memory, 0), "vkBindImageMemory");
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            internal void Acquire(int index, uint milliseconds)
            {
                // Vortice の void 版では正の WAIT_TIMEOUT / WAIT_ABANDONED を区別できない。
                // IDXGIKeyedMutex は IDXGIDeviceSubObject の直後にこの 2 メソッドを持つ。
                var self = mutex!.NativePointer;
                var acquire = (delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)(*(nint**)self)[8];
                var result = AcquireResultForTests?.Invoke(index) ?? acquire(self, 1, milliseconds);
                GC.KeepAlive(mutex);
                if (result == 258)
                {
                    throw new TimeoutException("IDXGIKeyedMutex.AcquireSync timed out.");
                }
                CheckMutex(result, "AcquireSync");
            }

            internal void Release(int index)
            {
                var self = mutex!.NativePointer;
                var release = (delegate* unmanaged[Stdcall]<nint, ulong, int>)(*(nint**)self)[9];
                var result = ReleaseResultForTests?.Invoke(index) ?? release(self, 0);
                GC.KeepAlive(mutex);
                CheckMutex(result, "ReleaseSync");
                UsedByD3D = true;
            }

            private static void CheckMutex(int result, string operation)
            {
                if (result != 0)
                {
                    throw new COMException($"IDXGIKeyedMutex.{operation} failed (0x{result:X8}).", result);
                }
            }

            public void Dispose()
            {
                if (Image != 0)
                {
                    vkDestroyImage(owner.device, Image, owner.allocator);
                }

                if (Memory != 0)
                {
                    vkFreeMemory(owner.device, Memory, owner.allocator);
                }

                mutex?.Dispose();
                View?.Dispose();
                Texture?.Dispose();
            }
        }
    }
}


using System.Numerics;
using AVBufferRef = FFmpeg.AutoGen.AVBufferRef;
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
        private readonly ulong commandPool, completion, sharedSemaphore;
        private readonly nint command;
        private readonly ID3D11Fence? sharedFence;
        private readonly Plane?[] planes = new Plane?[PlaneCount];
        private D3D11SourceRgbConstantBuffer? constants;
        private D3D11ColorEncodingDispatch.Resources? workspace;
        private bool viewsValidated;
        private readonly ID3D11ShaderResourceView[] views = new ID3D11ShaderResourceView[PlaneCount];
        private readonly ID3D11DeviceChild[] resources = new ID3D11DeviceChild[PlaneCount * 2];
        private readonly InputMemoryShare? memory;
        private AVBufferRef* retainedDevice;
        private FfmpegVulkanFrame? pendingFrame;
        private ulong copyValue;
        private ulong readValue;

        internal D3D11VulkanProResBridge(ID3D11Device consumer, long expectedLuid, FfmpegVulkanFrame source,
            InputMemoryHost? memoryHost)
        {
            var frames = source.FramesContext;
            var decoder = (DecoderDevice*)frames->device_ctx->hwctx;
            width = source.Frame->width;
            height = source.Frame->height;
            if (!CanShare(decoder, expectedLuid, width, height))
            {
                throw new NotSupportedException("The Vulkan decoder and D3D11 device cannot share ProRes textures.");
            }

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
                using var consumer5 = consumer.QueryInterface<ID3D11Device5>();
                sharedFence = consumer5.CreateFence(0, FenceFlags.Shared);
                var semaphoreType = new SemaphoreType { Type = 1000207002, Kind = 1 };
                var semaphoreInfo = new CreateFlags { Type = 9, Next = &semaphoreType };
                ulong semaphore;
                Check(vkCreateSemaphore(device, &semaphoreInfo, allocator, &semaphore), "vkCreateSemaphore");
                sharedSemaphore = semaphore;
                ImportFence(sharedFence);

                var chromaWidth = (width + 1) / 2;
                memory = InputMemoryShare.Own(InputResourceMemory.Reserve(
                    memoryHost is null ? null : InputResourceMemory.For(consumer, host: memoryHost),
                    checked((long)(width + chromaWidth * 2) * height * 2), 0, "video-vulkan-prores-shared-planes"));
                for (var i = 0; i < PlaneCount; i++)
                {
                    var plane = new Plane(this, consumer, i == 0 ? width : chromaWidth, height);
                    planes[i] = plane;
                    views[i] = plane.View!;
                    resources[2 * i] = plane.Texture!;
                    resources[2 * i + 1] = plane.View!;
                }

                memory?.Commit();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal bool CopyInFlight => pendingFrame is not null;

        internal bool Matches(FfmpegVulkanFrame frame) =>
            frame.Frame->width == width && frame.Frame->height == height
            && ((DecoderDevice*)frame.FramesContext->device_ctx->hwctx)->Device == device;

        internal void Convert(D3D11DeviceSubmissionOwner owner, FfmpegVulkanFrame source, SourceRgbReconstructionPlan plan,
            D3D11ColorEncodingDispatch.ValidatedOutput output, TimeSpan timeout, Action<D3D11SubmissionState> observe,
            Func<D3D11PendingCanonicalCompletion, bool>? enqueuePublication)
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

            CopyAndWait(source, timeout);
            // D3D11 の実行キューでも共有フェンスを待つ。Vulkan フェンスの待機は FFmpeg 面の返却とコマンドの再利用に使う。
            using (var immediate = owner.Device.ImmediateContext.QueryInterface<ID3D11DeviceContext4>())
            using (var multithread = immediate.QueryInterface<ID3D11Multithread>())
            {
                multithread.Enter();
                try
                {
                    immediate.Wait(sharedFence!, copyValue);
                }
                finally { multithread.Leave(); }
            }

            D3D11ColorEncodingDispatch.Execute(owner, width, height, output.Texture, bytecode, views, resources, timeout,
                observe, constantBuffer.Buffer, context => constantBuffer.Update(context, in options),
                reusable: workspace, physicalMemory: [memory, constantBuffer.Memory], validatePixels: validatePixels,
                outputView: output.View, validatedOutput: output,
                prepareCompletion: enqueuePublication is null ? null : pending => () =>
                {
                    // 次の Vulkan コピーが今回の D3D11 読み取りを追い越さないよう、同じ共有時系列に値を積む。
                    using var immediate = owner.Device.ImmediateContext.QueryInterface<ID3D11DeviceContext4>();
                    using var multithread = immediate.QueryInterface<ID3D11Multithread>();
                    multithread.Enter();
                    try
                    {
                        var value = checked(copyValue + 1);
                        immediate.Signal(sharedFence!, value);
                        immediate.Flush();
                        readValue = value;
                    }
                    finally { multithread.Leave(); }
                    return enqueuePublication(pending);
                });
        }

        private void ImportFence(ID3D11Fence fence)
        {
            using var handle = new SafeFileHandle(fence.CreateSharedHandle(null, string.Empty), ownsHandle: true);
            var import = new SemaphoreImport
            {
                Type = 1000078000,
                Semaphore = sharedSemaphore,
                HandleType = D3D11Fence,
                Handle = handle.DangerousGetHandle(),
            };
            var importSemaphore = (delegate* unmanaged<nint, SemaphoreImport*, int>)Load("vkImportSemaphoreWin32HandleKHR");
            Check(importSemaphore(device, &import), "vkImportSemaphoreWin32HandleKHR");
        }

        private nint Load(string name)
        {
            var address = vkGetDeviceProcAddr(device, name);
            return address != 0 ? address : throw new NotSupportedException($"{name} is unavailable on the Vulkan device.");
        }

        private void CopyAndWait(FfmpegVulkanFrame source, TimeSpan timeout)
        {
            var context = source.FramesContext;
            var configuration = (Frames*)context->hwctx;
            var frame = (Frame*)source.Frame->data[0];
            if (configuration is null || configuration->LayerCount != 1 || (configuration->Usage & 1) == 0
                || configuration->Lock == null || configuration->Unlock == null || frame->Images[PlaneCount] != 0)
            {
                throw new NotSupportedException("The Vulkan decoder did not allocate three transferable ProRes planes.");
            }

            var fence = completion;
            Check(vkResetFences(device, 1, &fence), "vkResetFences");
            Check(vkResetCommandPool(device, commandPool, 0), "vkResetCommandPool");
            var begin = new Begin { Type = 42, Flags = 1 };
            Check(vkBeginCommandBuffer(command, &begin), "vkBeginCommandBuffer");
            var waits = stackalloc ulong[PlaneCount + 1];
            var stages = stackalloc uint[PlaneCount + 1];
            var waitValues = stackalloc ulong[PlaneCount + 1];
            var signals = stackalloc ulong[PlaneCount + 1];
            var signalValues = stackalloc ulong[PlaneCount + 1];
            configuration->Lock(context, frame);
            try
            {
                for (var i = 0; i < PlaneCount; i++)
                {
                    if (frame->Images[i] == 0 || frame->Semaphores[i] == 0 || configuration->Formats[i] != R16Unorm
                        || (frame->QueueFamilies[i] != QueueIgnored && frame->QueueFamilies[i] != family)
                        || (i > 0 && frame->Semaphores[i] == frame->Semaphores[0])
                        || (i == 2 && frame->Semaphores[i] == frame->Semaphores[1]))
                    {
                        throw new NotSupportedException("The Vulkan ProRes plane format or queue ownership is unsupported.");
                    }

                    RecordPlane(frame, i, planes[i]!);
                    waits[i] = signals[i] = frame->Semaphores[i];
                    stages[i] = Transfer;
                    waitValues[i] = frame->Values[i];
                    signalValues[i] = checked(waitValues[i] + 1);
                }

                Check(vkEndCommandBuffer(command), "vkEndCommandBuffer");
                var waitCount = (uint)PlaneCount;
                if (readValue != 0)
                {
                    waits[PlaneCount] = sharedSemaphore;
                    stages[PlaneCount] = Transfer;
                    waitValues[PlaneCount] = readValue;
                    waitCount++;
                }

                signals[PlaneCount] = sharedSemaphore;
                signalValues[PlaneCount] = checked(Math.Max(copyValue, readValue) + 1);
                var timeline = new Timeline
                {
                    Type = 1000207003,
                    WaitCount = waitCount,
                    WaitValues = waitValues,
                    SignalCount = PlaneCount + 1,
                    SignalValues = signalValues,
                };
                var buffer = command;
                var submit = new Submission
                {
                    Type = 4,
                    Next = &timeline,
                    WaitCount = waitCount,
                    WaitSemaphores = waits,
                    WaitStages = stages,
                    CommandCount = 1,
                    Commands = &buffer,
                    SignalCount = PlaneCount + 1,
                    SignalSemaphores = signals,
                };
                var decoder = (DecoderDevice*)context->device_ctx->hwctx;
                var held = FfmpegVulkanFrame.Retain(source.Frame);
                try
                {
                    decoder->LockQueue(context->device_ctx, family, 0);
                    try
                    {
                        Check(vkQueueSubmit(queue, 1, &submit, fence), "vkQueueSubmit");
                    }
                    finally { decoder->UnlockQueue(context->device_ctx, family, 0); }
                    pendingFrame = held;
                    held = null!;
                }
                finally { held?.Dispose(); }

                for (var i = 0; i < PlaneCount; i++)
                {
                    frame->Values[i] = signalValues[i];
                }

                copyValue = signalValues[PlaneCount];
            }
            finally { configuration->Unlock(context, frame); }

            Check(vkWaitForFences(device, 1, &fence, 1, checked((ulong)timeout.Ticks * 100)), "vkWaitForFences");
            readValue = 0;
            RetireFrame();
        }

        private void RecordPlane(Frame* frame, int index, Plane destination)
        {
            var source = frame->Images[index];
            var layout = frame->Layouts[index];
            var access = frame->Access[index];
            var barriers = stackalloc Barrier[2];
            barriers[0] = MakeBarrier(source, layout, TransferSource, access, ReadTransfer, QueueIgnored, QueueIgnored);
            barriers[1] = MakeBarrier(destination.Image, General, TransferDestination, 0, WriteTransfer, QueueExternal, family);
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

        public void Dispose()
        {
            if (pendingFrame is not null)
            {
                // 完了を確認できないフレームと共有面は待機側に移し、UI のタイムアウトで解放しない。
                _ = Task.Run(DisposeAfterCopy);
                return;
            }

            ReleaseResources();
        }

        private void DisposeAfterCopy()
        {
            var fence = completion;
            var result = vkWaitForFences(device, 1, &fence, 1, ulong.MaxValue);
            if (result is 0 or -4) // VK_SUCCESS / VK_ERROR_DEVICE_LOST
            {
                RetireFrame();
                ReleaseResources();
            }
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

            if (sharedSemaphore != 0)
            {
                vkDestroySemaphore(device, sharedSemaphore, allocator);
            }

            sharedFence?.Dispose();
            foreach (var plane in planes)
            {
                plane?.Dispose();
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
            private readonly ulong memory;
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

            internal Plane(D3D11VulkanProResBridge owner, ID3D11Device consumer, int width, int height)
            {
                this.owner = owner;
                Extent = new((uint)width, (uint)height);
                var device = owner.device;
                try
                {
                    Texture = consumer.CreateTexture2D(new Texture2DDescription(Format.R16_UInt, width, height, mipLevels: 1,
                        bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget, miscFlags: ResourceOptionFlags.Shared));
                    View = consumer.CreateShaderResourceView(Texture);
                    using var dxgi = Texture.QueryInterface<IDXGIResource>();
                    var handle = dxgi.SharedHandle;
                    var external = new ExternalType { Type = 1000072001, HandleType = TextureKmt };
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
                    Check(getMemoryProperties(device, TextureKmt, handle, &handleProperties), "vkGetMemoryWin32HandlePropertiesKHR");
                    var types = requirements.MemoryTypes & handleProperties.MemoryTypes;
                    if (types == 0)
                    {
                        throw new NotSupportedException("No Vulkan memory type can import the D3D11 ProRes texture.");
                    }

                    var dedicated = new Dedicated { Type = 1000127001, Image = image };
                    var import = new HandleImport { Type = 1000073000, Next = &dedicated, HandleType = TextureKmt, Handle = handle };
                    var allocation = new Allocation
                    {
                        Type = 5,
                        Next = &import,
                        Size = requirements.Size,
                        MemoryType = (uint)BitOperations.TrailingZeroCount(types),
                    };
                    ulong allocationMemory;
                    Check(vkAllocateMemory(device, &allocation, owner.allocator, &allocationMemory), "vkAllocateMemory (D3D11 texture)");
                    memory = allocationMemory;
                    Check(vkBindImageMemory(device, image, memory, 0), "vkBindImageMemory");
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                if (Image != 0)
                {
                    vkDestroyImage(owner.device, Image, owner.allocator);
                }

                if (memory != 0)
                {
                    vkFreeMemory(owner.device, memory, owner.allocator);
                }

                View?.Dispose();
                Texture?.Dispose();
            }
        }
    }
}


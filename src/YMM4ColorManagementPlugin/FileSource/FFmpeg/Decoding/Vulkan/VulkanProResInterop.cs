using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan
{
    // FFmpeg.AutoGen には Vulkan の公開構造体がないため、同梱ビルドの Windows x64 ABI に限って読む。
    internal static unsafe class VulkanProResInterop
    {
        internal const uint QueueIgnored = uint.MaxValue;
        internal const uint QueueExternal = uint.MaxValue - 1;
        internal const uint Transfer = 0x1000;
        internal const uint AllCommands = 0x10000;
        internal const uint ReadTransfer = 0x800;
        internal const uint WriteTransfer = 0x1000;
        internal const int General = 1;
        internal const int TransferSource = 6;
        internal const int TransferDestination = 7;
        internal const int R16Unorm = 70;
        internal const int R16Uint = 74;
        internal const uint D3D11Texture = 0x08;
        internal const uint ImageUsage = 2 | 4 | 16; // 転送先、サンプル、D3D11 の描画先用の共有形式
        private const uint ExpectedAvutilVersion = (60 << 16) | (30 << 8) | 100;

        internal static bool SupportsRuntime =>
            RuntimeInformation.ProcessArchitecture == Architecture.X64
            && ffmpeg.avutil_version() == ExpectedAvutilVersion
            && ffmpeg.av_version_info() == "N-124026-g96f82f4fbb-20260417";

        [StructLayout(LayoutKind.Explicit)]
        internal struct DecoderDevice
        {
            [FieldOffset(0)] internal nint Allocator;
            [FieldOffset(24)] internal nint PhysicalDevice;
            [FieldOffset(32)] internal nint Device;
            [FieldOffset(296)] internal byte** Extensions;
            [FieldOffset(304)] internal int ExtensionCount;
            [FieldOffset(308)] internal uint GraphicsFamily;
            [FieldOffset(312)] internal uint GraphicsQueueCount;
            [FieldOffset(352)] internal delegate* unmanaged[Cdecl]<AVHWDeviceContext*, uint, uint, void> LockQueue;
            [FieldOffset(360)] internal delegate* unmanaged[Cdecl]<AVHWDeviceContext*, uint, uint, void> UnlockQueue;
            internal bool HasExtension(string name)
            {
                if (ExtensionCount is < 1 or > 128 || Extensions == null)
                {
                    return false;
                }

                for (var i = 0; i < ExtensionCount; i++)
                {
                    if (Marshal.PtrToStringAnsi((nint)Extensions[i]) == name)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        [StructLayout(LayoutKind.Explicit)]
        internal struct Frames
        {
            [FieldOffset(0)] internal int Tiling;
            [FieldOffset(4)] internal uint Usage;
            [FieldOffset(88)] internal fixed int Formats[8];
            [FieldOffset(120)] internal int LayerCount;
            [FieldOffset(128)] internal delegate* unmanaged[Cdecl]<AVHWFramesContext*, Frame*, void> Lock;
            [FieldOffset(136)] internal delegate* unmanaged[Cdecl]<AVHWFramesContext*, Frame*, void> Unlock;
        }

        [StructLayout(LayoutKind.Explicit)]
        internal struct Frame
        {
            [FieldOffset(0)] internal fixed ulong Images[8];
            [FieldOffset(204)] internal fixed uint Access[8];
            [FieldOffset(236)] internal fixed int Layouts[8];
            [FieldOffset(272)] internal fixed ulong Semaphores[8];
            [FieldOffset(336)] internal fixed ulong Values[8];
            [FieldOffset(472)] internal fixed uint QueueFamilies[8];
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Extent(uint width, uint height)
        {
            internal uint Width = width, Height = height, Depth = 1;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ImageCreate
        {
            internal int Type;
            internal void* Next;
            internal uint Flags, Kind;
            internal int Format;
            internal Extent Size;
            internal uint MipLevels, ArrayLayers, Samples, Tiling, Usage, Sharing, QueueCount;
            internal uint* QueueFamilies;
            internal int InitialLayout;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ExternalType
        {
            internal int Type;
            internal void* Next;
            internal uint HandleType;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ExternalImageQuery
        {
            internal int Type;
            internal void* Next;
            internal int Format;
            internal uint Kind, Tiling, Usage, Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ExternalImageProperties
        {
            internal int Type;
            internal void* Next;
            internal uint Features, ExportFromImported, Compatible;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ImageProperties
        {
            internal int Type;
            internal void* Next;
            internal Extent MaxExtent;
            internal uint MaxMipLevels, MaxArrayLayers, SampleCounts;
            internal ulong MaxResourceSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct HandleImport
        {
            internal int Type;
            internal void* Next;
            internal uint HandleType;
            internal nint Handle, Name;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct HandleProperties
        {
            internal int Type;
            internal void* Next;
            internal uint MemoryTypes;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Dedicated
        {
            internal int Type;
            internal void* Next;
            internal ulong Image, Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MemoryRequirements
        {
            internal ulong Size, Alignment;
            internal uint MemoryTypes;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Allocation
        {
            internal int Type;
            internal void* Next;
            internal ulong Size;
            internal uint MemoryType;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct KeyedMutex
        {
            internal int Type;
            internal void* Next;
            internal uint AcquireCount;
            internal ulong* AcquireMemory;
            internal ulong* AcquireKeys;
            internal uint* AcquireTimeouts;
            internal uint ReleaseCount;
            internal ulong* ReleaseMemory;
            internal ulong* ReleaseKeys;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CommandPool
        {
            internal int Type;
            internal void* Next;
            internal uint Flags, QueueFamily;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CommandAllocation
        {
            internal int Type;
            internal void* Next;
            internal ulong Pool;
            internal uint Level, Count;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Begin
        {
            internal int Type;
            internal void* Next;
            internal uint Flags;
            internal nint Inheritance;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CreateFlags
        {
            internal int Type;
            internal void* Next;
            internal uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Barrier
        {
            internal int Type;
            internal void* Next;
            internal uint SrcAccess, DstAccess;
            internal int OldLayout, NewLayout;
            internal uint SrcFamily, DstFamily;
            internal ulong Image;
            internal uint Aspect, BaseMipLevel, LevelCount, BaseLayer, LayerCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CopyRegion
        {
            internal uint SrcAspect, SrcLevel, SrcBaseLayer, SrcLayers;
            internal int SrcX, SrcY, SrcZ;
            internal uint DstAspect, DstLevel, DstBaseLayer, DstLayers;
            internal int DstX, DstY, DstZ;
            internal Extent Extent;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Timeline
        {
            internal int Type;
            internal void* Next;
            internal uint WaitCount;
            internal ulong* WaitValues;
            internal uint SignalCount;
            internal ulong* SignalValues;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Submission
        {
            internal int Type;
            internal void* Next;
            internal uint WaitCount;
            internal ulong* WaitSemaphores;
            internal uint* WaitStages;
            internal uint CommandCount;
            internal nint* Commands;
            internal uint SignalCount;
            internal ulong* SignalSemaphores;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IdProperties
        {
            internal int Type;
            internal void* Next;
            internal fixed byte DeviceId[16];
            internal fixed byte DriverId[16];
            internal long Luid;
            internal uint NodeMask, LuidValid;
        }

        internal static bool CanShare(DecoderDevice* decoder, long luid, int width, int height) =>
            decoder is not null && decoder->Device != 0 && decoder->PhysicalDevice != 0
            && decoder->LockQueue != null && decoder->UnlockQueue != null && decoder->GraphicsQueueCount != 0
            && decoder->HasExtension("VK_KHR_external_memory_win32")
            && decoder->HasExtension("VK_KHR_win32_keyed_mutex")
            && GetLuid(decoder->PhysicalDevice) == luid
            && SupportsSharedImages(decoder->PhysicalDevice, width, height);

        internal static long? GetLuid(nint physicalDevice)
        {
            var id = new IdProperties { Type = 1000071004 };
            var properties = stackalloc ulong[128];
            properties[0] = 1000059001; // VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2
            properties[1] = (ulong)&id;
            vkGetPhysicalDeviceProperties2(physicalDevice, properties);
            return id.LuidValid != 0 ? id.Luid : null;
        }

        private static bool SupportsSharedImages(nint physicalDevice, int width, int height)
        {
            var external = new ExternalType { Type = 1000071000, HandleType = D3D11Texture };
            var query = new ExternalImageQuery { Type = 1000059004, Next = &external, Kind = 1, Format = R16Uint, Usage = ImageUsage };
            var handles = new ExternalImageProperties { Type = 1000071001 };
            var properties = new ImageProperties { Type = 1000059003, Next = &handles };
            return vkGetPhysicalDeviceImageFormatProperties2(physicalDevice, &query, &properties) == 0
                && (handles.Features & 4) != 0 && (handles.Compatible & D3D11Texture) != 0
                && width > 0 && height > 0 && width <= properties.MaxExtent.Width && height <= properties.MaxExtent.Height;
        }

        internal static void Check(int result, string operation)
        {
            if (result != 0)
            {
                throw new VulkanOperationException(operation, result);
            }
        }

        [DllImport("vulkan-1.dll")] private static extern void vkGetPhysicalDeviceProperties2(nint device, void* properties);
        [DllImport("vulkan-1.dll")] private static extern int vkGetPhysicalDeviceImageFormatProperties2(nint device, ExternalImageQuery* query, ImageProperties* properties);
        [DllImport("vulkan-1.dll")] internal static extern nint vkGetDeviceProcAddr(nint device, [MarshalAs(UnmanagedType.LPStr)] string name);
        [DllImport("vulkan-1.dll")] internal static extern void vkGetDeviceQueue(nint device, uint family, uint index, nint* queue);
        [DllImport("vulkan-1.dll")] internal static extern int vkCreateImage(nint device, ImageCreate* info, nint allocator, ulong* image);
        [DllImport("vulkan-1.dll")] internal static extern void vkDestroyImage(nint device, ulong image, nint allocator);
        [DllImport("vulkan-1.dll")] internal static extern void vkGetImageMemoryRequirements(nint device, ulong image, MemoryRequirements* requirements);
        [DllImport("vulkan-1.dll")] internal static extern int vkAllocateMemory(nint device, Allocation* info, nint allocator, ulong* memory);
        [DllImport("vulkan-1.dll")] internal static extern void vkFreeMemory(nint device, ulong memory, nint allocator);
        [DllImport("vulkan-1.dll")] internal static extern int vkBindImageMemory(nint device, ulong image, ulong memory, ulong offset);
        [DllImport("vulkan-1.dll")] internal static extern int vkCreateCommandPool(nint device, CommandPool* info, nint allocator, ulong* pool);
        [DllImport("vulkan-1.dll")] internal static extern void vkDestroyCommandPool(nint device, ulong pool, nint allocator);
        [DllImport("vulkan-1.dll")] internal static extern int vkResetCommandPool(nint device, ulong pool, uint flags);
        [DllImport("vulkan-1.dll")] internal static extern int vkAllocateCommandBuffers(nint device, CommandAllocation* info, nint* command);
        [DllImport("vulkan-1.dll")] internal static extern int vkBeginCommandBuffer(nint command, Begin* info);
        [DllImport("vulkan-1.dll")] internal static extern int vkEndCommandBuffer(nint command);
        [DllImport("vulkan-1.dll")] internal static extern void vkCmdPipelineBarrier(nint command, uint srcStage, uint dstStage, uint flags,
            uint memoryCount, void* memory, uint bufferCount, void* buffers, uint imageCount, Barrier* images);
        [DllImport("vulkan-1.dll")] internal static extern void vkCmdCopyImage(nint command, ulong source, int sourceLayout, ulong destination, int destinationLayout,
            uint regionCount, CopyRegion* regions);
        [DllImport("vulkan-1.dll")] internal static extern int vkCreateFence(nint device, CreateFlags* info, nint allocator, ulong* fence);
        [DllImport("vulkan-1.dll")] internal static extern void vkDestroyFence(nint device, ulong fence, nint allocator);
        [DllImport("vulkan-1.dll")] internal static extern int vkResetFences(nint device, uint count, ulong* fences);
        [DllImport("vulkan-1.dll")] internal static extern int vkWaitForFences(nint device, uint count, ulong* fences, uint waitAll, ulong nanoseconds);
        [DllImport("vulkan-1.dll")] internal static extern int vkQueueSubmit(nint queue, uint count, Submission* submissions, ulong fence);
    }

    internal sealed class VulkanOperationException(string operation, int result, string? details = null)
        : InvalidOperationException($"{operation} returned VkResult {result}." + (details is null ? "" : " " + details))
    {
        internal bool DeviceLost => result == -4; // VK_ERROR_DEVICE_LOST
        internal bool MemoryExhausted => result is -1 or -2; // VK_ERROR_OUT_OF_HOST_MEMORY / VK_ERROR_OUT_OF_DEVICE_MEMORY
    }
}


using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Packing
{
    /// <summary>確定した出力形式に従い、全プレーンを単一の Raw Buffer に書き込みます。</summary>
    internal sealed class GpuPackingStage : IDisposable
    {
        // Raw Buffer と P010 の両シェーダーで同じ cbuffer を使う。
        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct Constants(uint Width, uint Height, uint Flags, uint Shift,
            uint StepX, uint StepY, uint SampleHeight, uint ThreadsPerRow,
            uint UOffset, uint VOffset, uint SemiPlanar, uint Rgb24);

        private const int ThreadsPerGroup = 256;
        private static readonly Lazy<byte[]> GeneralBytecode = new(() => ShaderBytecodeResource.Read(typeof(GpuPackingStage).Assembly,
            "YMM4ColorManagementPlugin.FileWriter.FFmpeg.Shaders.PackGeneral.cso"));
        private readonly int groupsX, groupsY;
        private readonly ID3D11ComputeShader shader;
        private readonly ID3D11Buffer constants;
        private readonly ID3D11UnorderedAccessView uav;
        private int disposed;

        internal static int ConstantBytes => Marshal.SizeOf<Constants>();
        internal ID3D11Buffer Output { get; }

        internal GpuPackingStage(ID3D11Device device, ResolvedOutputLayout layout, PackedBufferLayout buffer)
        {
            int samples = layout.SignalBitDepth == 10 ? 2 : 4;
            int pixels = checked(layout.Width * layout.Height);
            int groups = (pixels - 1) / (samples * ThreadsPerGroup) + 1;
            groupsY = (groups - 1) / 65535 + 1;
            groupsX = (groups - 1) / groupsY + 1;
            try
            {
                shader = device.CreateComputeShader(GeneralBytecode.Value);
                constants = CreateConstants(device, layout, buffer, (uint)groupsX * ThreadsPerGroup);
                Output = CreateOutput(device, buffer.AllocatedBytes);
                uav = CreateView(device, Output, buffer.AllocatedBytes);
            }
            catch (Exception primary)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup) { throw new GpuOutputResourceCleanupException("Packing construction and rollback failed.", primary, cleanup); }
                throw;
            }
        }

        internal static ID3D11Buffer CreateConstants(ID3D11Device device, ResolvedOutputLayout layout,
            PackedBufferLayout? buffer = null, uint threadsPerRow = 0)
        {
            uint flags = (layout.Range == "full" ? 1u : 0u)
                | (layout.Matrix == "bt2020nc" ? 2u : 0u)
                | (layout.PixelFormat == "rgb" ? 4u : 0u)
                | (layout.SignalBitDepth == 10 ? 8u : 0u);
            var storage = layout.Storage;
            var planes = buffer?.Planes;
            var values = new Constants((uint)layout.Width, (uint)layout.Height, flags, (uint)storage.UnusedLowBits,
                (uint)storage.WidthMultiple, (uint)storage.HeightMultiple,
                layout.PixelFormat == "yuv420" && layout.ChromaLocation == "left" ? 2u : 1u,
                threadsPerRow,
                planes?.Count >= 2 ? (uint)planes[1].GpuOffset : 0,
                planes?.Count == 3 ? (uint)planes[2].GpuOffset : 0,
                planes?.Count == 2 ? 1u : 0u, planes?.Count == 1 ? 1u : 0u);
            return CreateConstants(device, values);
        }

        private static ID3D11Buffer CreateConstants(ID3D11Device device, Constants values) =>
            device.CreateBuffer(values, new BufferDescription(ConstantBytes, BindFlags.ConstantBuffer, ResourceUsage.Immutable));

        private static ID3D11Buffer CreateOutput(ID3D11Device device, int bytes) =>
            device.CreateBuffer(bytes, BindFlags.UnorderedAccess, miscFlags: ResourceOptionFlags.BufferAllowRawViews);

        private static ID3D11UnorderedAccessView CreateView(ID3D11Device device, ID3D11Buffer output, int bytes) =>
            device.CreateUnorderedAccessView(output, new UnorderedAccessViewDescription(output, Format.R32_Typeless,
                numElements: bytes / 4, flags: BufferUnorderedAccessViewFlags.Raw));

        internal void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView encoded)
        {
            context.CSSetShader(shader);
            context.CSSetConstantBuffer(0, constants);
            context.CSSetShaderResource(0, encoded);
            context.CSSetUnorderedAccessView(0, uav);
            context.Dispatch(groupsX, groupsY, 1);
            ClearComputeBindings(context);
        }

        internal static unsafe bool ValidateP010TieRoundingForTests(ID3D11Device device, ID3D11DeviceContext context)
        {
            using var tieShader = device.CreateComputeShader(ShaderBytecodeResource.Read(typeof(GpuPackingStage).Assembly,
                "YMM4ColorManagementPlugin.FileWriter.FFmpeg.Shaders.TieQuant.cso"));
            using var parameters = CreateConstants(device, new Constants(0, 0, 8, 6, 0, 0, 0, 0, 0, 0, 0, 0));
            using var output = CreateOutput(device, 16);
            using var view = CreateView(device, output, 16);
            using var staging = device.CreateBuffer(16, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
            context.CSSetShader(tieShader);
            context.CSSetConstantBuffer(0, parameters);
            context.CSSetUnorderedAccessView(0, view);
            context.Dispatch(1, 1, 1);
            ClearComputeBindings(context);
            context.CopyResource(staging, output);
            var map = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var p = (uint*)map.DataPointer;
                return p[0] == (101u << 6) && p[1] == (102u << 6) && p[2] == (501u << 6) && p[3] == (502u << 6);
            }
            finally { context.Unmap(staging, 0); }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                DisposeAll(uav, Output, constants, shader);
            }
            catch { IsolateNative(); throw; }
            GpuOutputConstructionTestHooks.ObserveDisposed("packing");
        }
        internal void IsolateNative() => NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { uav, Output, constants, shader }.OfType<SharpGen.Runtime.ComObject>().Where(r => r.NativePointer != 0));

        internal static void ClearComputeBindings(ID3D11DeviceContext context)
        {
            context.CSSetUnorderedAccessView(0, null!);
            context.CSSetShaderResource(0, null!);
            context.CSSetConstantBuffer(0, null!);
            context.CSSetShader(null!);
        }
        internal static void DisposeAll(params IDisposable?[] resources)
        {
            Exception? failure = null;
            foreach (var resource in resources)
            {
                try
                {
                    GpuOutputConstructionTestHooks.DisposeNative(resource, "packing");
                }
                catch (Exception ex) { failure ??= ex; }
            }

            if (failure is not null)
            {
                throw new GpuOutputResourceCleanupException("packing native cleanup failed.", failure);
            }
        }
    }
}

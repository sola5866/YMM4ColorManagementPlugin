// シェーダーに渡す変換定数を所有し、GPU 完了までの参照は提出側に渡す。
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11
{
    internal sealed class D3D11SourceRgbConstantBuffer : IDisposable
    {
        internal ID3D11Buffer Buffer { get; }
        internal InputMemoryShare? Memory { get; }

        internal D3D11SourceRgbConstantBuffer(ID3D11Device device, InputGpuMemoryBudget? capacity)
        {
            var size = Marshal.SizeOf<D3D11SourceRgbReconstructionOptions>();
            if (size != D3D11SourceRgbReconstructionOptions.ByteSize)
            {
                throw new InvalidOperationException("The Source RGB constant buffer must use five 16-byte registers.");
            }

            Memory = InputMemoryShare.Own(InputResourceMemory.Reserve(capacity, size, 0, "video-decoder-constants"));
            try
            {
                Buffer = device.CreateBuffer(new BufferDescription(size, BindFlags.ConstantBuffer));
                Memory?.Commit();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Update(ID3D11DeviceContext context, in D3D11SourceRgbReconstructionOptions options) =>
            context.UpdateSubresource(in options, Buffer);

        public void Dispose()
        {
            try
            {
                D3D11ColorEncodingDispatch.DisposePhysical(Memory, [Buffer]);
            }
            finally { Memory?.Dispose(); }
        }
    }
}

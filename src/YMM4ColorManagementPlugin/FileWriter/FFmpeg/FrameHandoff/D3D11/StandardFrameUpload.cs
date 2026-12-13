using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Completion;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff.D3D11
{
    /// <summary>標準コールバック中だけ BGRA8 を借り、Writer が所有する入力面に直接転送します。</summary>
    internal readonly record struct StandardFrameUpload(byte[]? Pixels, ID2D1Bitmap1? Bitmap)
    {
        internal unsafe void Upload(GpuCompletionQueue queue, ID3D11Texture2D destination, int width, int height, ref bool submitted)
        {
            int stride = checked(width * 4);
            if (Pixels is { } pixels)
            {
                if (pixels.Length != checked(stride * height))
                {
                    throw new InvalidDataException("Standard frame dimensions differ.");
                }

                fixed (byte* data = pixels)
                {
                    Update(queue, destination, (nint)data, stride, ref submitted);
                }
                return;
            }

            // 行末にパディングがあっても、ホストの配置のまま読み取る。Map の待ちは出力側のロックの外に置く。
            var bitmap = Bitmap ?? throw new InvalidDataException("Missing standard frame.");
            if (bitmap.PixelSize.Width != width || bitmap.PixelSize.Height != height)
            {
                throw new InvalidDataException("Standard bitmap dimensions differ.");
            }

            var mapped = bitmap.Map(MapOptions.Read);
            try
            {
                if (mapped.Pitch < stride || mapped.Bits == 0)
                {
                    throw new InvalidDataException("Invalid standard bitmap mapping.");
                }

                Update(queue, destination, mapped.Bits, checked((int)mapped.Pitch), ref submitted);
            }
            finally
            {
                bitmap.Unmap();
            }
        }

        private static void Update(GpuCompletionQueue queue, ID3D11Texture2D destination, nint source, int pitch, ref bool submitted)
        {
            // UpdateSubresource が戻る時点で CPU の借用は終了する。色変換は同じ即時コンテキストで転送の後に実行する。
            using var scope = queue.EnterContext();
            queue.ThrowIfStopped();
            submitted = true;
            queue.Context.UpdateSubresource(destination, 0, null, source, pitch, 0);
            queue.CheckDevice();
        }
    }
}

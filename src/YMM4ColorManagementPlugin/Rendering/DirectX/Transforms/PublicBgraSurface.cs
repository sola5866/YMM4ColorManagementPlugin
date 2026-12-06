using System.Diagnostics;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal static class PublicBgraSurface
    {
        internal static FrameImageHold Pack(ID2D1DeviceContext render, ID3D11Device1 device,
            FrameImageHold source, AlphaMode alpha, float dpiX, float dpiY)
        {
            using var input = source.Image.QueryInterface<ID2D1Bitmap1>();
            var size = input.PixelSize;
            const Format format = Format.B8G8R8A8_UNorm;
            var nativeAlpha = alpha == AlphaMode.Opaque
                ? Vortice.DCommon.AlphaMode.Ignore : Vortice.DCommon.AlphaMode.Premultiplied;
            var bytes = DirectXResourceMemory.BitmapBytes(render, size.Width, size.Height, format);
            var allocation = DirectXResourceMemory.Reserve(DirectXResourceMemory.For(device), bytes, 0, "public-bgra8");
            FrameImageHold? result = null;
            bool drawAttempted = false;
            bool completed = false;
            try
            {
                var bitmap = render.CreateBitmap(size, new BitmapProperties1(new(format, nativeAlpha), dpiX, dpiY, BitmapOptions.Target));
                result = new(bitmap, [], allocation);
                var claim = allocation;
                allocation = null;
                claim?.Commit();
                using var identity = new DirectXFrameIdentityOwner(render);
                using var completion = DirectXCompletionMarker.Acquire(identity, render);
                render.SetDpi(dpiX, dpiY);
                render.Target = bitmap;
                render.BeginDraw();
                drawAttempted = true;
                try
                {
                    // シェーダーが選んだコード値を転送します。拡大縮小や合成は行いません。
                    render.DrawImage(input, InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                }
                finally
                {
                    try { render.EndDraw().CheckError(); }
                    finally { render.Target = null; }
                }

                WaitForCopy(completion);
                completed = true;
                return result;
            }
            finally
            {
                if (!completed && drawAttempted)
                {
                    source.Retain().Isolate();
                    result!.Isolate();
                }
                else if (!completed)
                {
                    result?.Dispose();
                }
                allocation?.Dispose();
            }
        }

        private static void WaitForCopy(DirectXCompletionMarker completion)
        {
            var status = completion.Enqueue(completion.Stamp);
            var start = Stopwatch.GetTimestamp();
            if (status == CompositeFrameStatus.Success)
            {
                do
                {
                    status = completion.Poll(completion.Stamp);
                    if (status != CompositeFrameStatus.Busy)
                    {
                        break;
                    }
                    Thread.Sleep(1);
                } while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10));
            }

            if (status == CompositeFrameStatus.Busy)
            {
                throw new TimeoutException("BGRA8 の GPU 転送の完了を確認できません。");
            }
            if (status != CompositeFrameStatus.Success)
            {
                throw new NotSupportedException($"BGRA8 の GPU 転送に失敗しました ({status})。", completion.Failure);
            }
        }
    }
}

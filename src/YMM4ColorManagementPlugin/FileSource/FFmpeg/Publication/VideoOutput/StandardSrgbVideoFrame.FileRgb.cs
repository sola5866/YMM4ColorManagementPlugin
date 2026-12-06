using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using AlphaMode = Vortice.DCommon.AlphaMode;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput
{
    internal sealed partial class StandardSrgbVideoFrame
    {
        private static StandardSrgbVideoFrame PrepareBrushFrame(ID2D1DeviceContext render, InputMemoryHost memoryHost,
            ID2D1Bitmap1 source, RawVideoFrame raw, Action<Task> trackCleanup, bool keepSourceColor,
            ref IDisposable? owner)
        {
            using var surface = source.Surface;
            using var input = surface.QueryInterface<ID3D11Texture2D>();
            using var device = input.Device.QueryInterface<ID3D11Device>();
            using var submission = new D3D11DeviceSubmissionOwner(device, memoryHost);
            if (keepSourceColor)
            {
                var color = raw.Resolution.Effective ?? throw new InvalidOperationException("File video source color was not resolved.");
                owner = null;
                return CopyRgb(render, submission, source, input, raw, Format.R32G32B32A32_Float, trackCleanup,
                    ((int)color.Primaries, (int)color.Transfer));
            }
            using var temporaryMemory = InputMemoryShare.Own(InputResourceMemory.Reserve(submission.Capacity, checked((long)raw.Width * raw.Height * 16), 0, "video-standalone-srgb-fp32"));
            using var converted = device.CreateTexture2D(new Texture2DDescription(Format.R32G32B32A32_Float, raw.Width, raw.Height,
                mipLevels: 1, bindFlags: BindFlags.UnorderedAccess | BindFlags.ShaderResource | BindFlags.RenderTarget));
            temporaryMemory?.Commit();
            using var view = device.CreateShaderResourceView(input);
            var bytes = Shader(raw.Resolution.Effective!);
            BeforeSrgbDispatchForTests?.Invoke(submission);
            var transferOwner = owner;
            owner = null;
            D3D11ColorEncodingDispatch.Execute(submission, raw.Width, raw.Height, converted, bytes, [view], [input, view], TimeSpan.FromSeconds(10), static _ => { }, physicalMemory: [temporaryMemory], ownerLease: transferOwner, trackCleanup: trackCleanup);
            using var convertedSurface = converted.QueryInterface<IDXGISurface>();
            using var image = render.CreateBitmapFromDxgiSurface(convertedSurface, new BitmapProperties1(new PixelFormat(Format.R32G32B32A32_Float, AlphaMode.Premultiplied), 96, 96));
            // コマンドの発行側は、この変更不可の FP32 出力を使えることを確認済み。
            // ブラシは同じ D2D デバイスで出力をサンプリングするため、BGRA8 の描画先は不要。
            var retainedMemory = temporaryMemory?.Share();
            try
            {
                return new StandardSrgbVideoFrame(image.QueryInterface<ID2D1Bitmap1>(), retainedMemory);
            }
            catch { retainedMemory?.Dispose(); throw; }
        }
    }
}

using ID2D1Bitmap1 = Vortice.Direct2D1.ID2D1Bitmap1;
using ID2D1Device2 = Vortice.Direct2D1.ID2D1Device2;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Commons;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution
{
    internal sealed partial class FfmpegWriterSession
    {
        private ColorSpace? inputColor;
        private ColorUpdateId? previous;

        public TimelineRgbSpace VideoInput => TimelineRgbSpace.ProjectOutput;

        public void PrepareColor(ColorWriterSessionInfo info, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (inputAttached != 0 || info.InputSpace != VideoInput || info.InputColor is null
                    || info.InputColor != info.ProjectOutput.Space)
                {
                    throw new InvalidOperationException("Writer requires a single ProjectOutput attachment.");
                }

                var transforms = host as IColorTextureTransforms;
                if (snapshot.Configuration.VideoEnabled && (transforms is null || host!.GetFeatureStatus(ColorFeature.Transforms) != ColorStatus.Success))
                {
                    throw new NotSupportedException("writer-project-output-transform-unavailable");
                }

                inputColor = info.InputColor;
                var output = info.ProjectOutput;
                var profile = snapshot.Configuration.VideoEnabled && snapshot.Configuration.UseProjectOutput
                    ? WriterColorTransformPlan.ProjectProfile(output.Space) : snapshot.Configuration.OutputColorSpace;
                Attach(profile, output.SdrWhiteNits, output.TargetPeakNits, cancellationToken, transforms);
            }
        }

        public void WriteColorManagedVideo(scoped ColorBitmapView frame)
        {
            try
            {
                lock (gate)
                {
                    var info = frame.Info;
                    var surface = frame.Description;
                    if (inputColor is null || info.ImageInfo.Color is not RgbFrameColor rgb || rgb.ColorSpace != inputColor
                        || info.ImageInfo is not { Precision: DrawPrecision.Float32, Alpha: AlphaMode.Premultiplied }
                        || surface is not { Format: PixelFormat.Rgba32Float, Alpha: AlphaMode.Premultiplied }
                        || surface.Width != snapshot.Input.Width || surface.Height != snapshot.Input.Height
                        || previous is { } last && (info.UpdateId.SourceId != last.SourceId || info.UpdateId.Revision <= last.Revision))
                    {
                        throw new InvalidDataException("Writer input does not match the attached color, surface or update.");
                    }

                    // 送信側の失敗は次の面を借りる前に伝える。最後の面なら CompleteInput が伝える。
                    pipeline?.ThrowIfFaulted();
                    try
                    {
                        WriteNativeFrame(frame.Bitmap, frame.GraphicsDevices);
                    }
                    catch (Exception error) when (ReferenceEquals(error, pipeline?.WorkerFailure))
                    {
                        // 受付時に再送出された非同期例外。コピー前か完了後なので、借用を正常に終える。
                        return;
                    }

                    previous = info.UpdateId;
                }
            }
            catch (Exception error)
            {
                // コピー完了が不明ならプールで隔離済み。同期コールバックの失敗をホストへ返し、貸出元も隔離する。
                AbortOutput(error);
                throw;
            }
        }

        public void WriteNativeFrame(ID2D1Bitmap1 bitmap, IGraphicsDevicesAndContext graphics)
        {
            var job = ActivePlan();
            FrameMemoryBudget? budget = null;
            if (pipeline is null)
            {
                using var graphicsDevice = graphics.DeviceContext.Device;
                using var d2d = graphicsDevice.QueryInterface<ID2D1Device2>();
                using var dxgi = d2d.DxgiDevice;
                using var device = dxgi.QueryInterface<ID3D11Device>();
                using var surface = bitmap.Surface;
                using var texture = surface.QueryInterface<ID3D11Texture2D>();
                using var actual = texture.Device;
                if (actual.NativePointer != device.NativePointer)
                {
                    throw new InvalidDataException("Writer input differs from its graphics device.");
                }

                budget = WriterMemoryServices.ObserveBudget(device);
            }

            WriteFrame(job, default, bitmap, budget);
        }

        public void CompleteInput() => FinalizeOutput();
    }
}

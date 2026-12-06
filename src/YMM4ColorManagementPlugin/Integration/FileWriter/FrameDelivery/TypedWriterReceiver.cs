using System.IO;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Writers;
using YukkuriMovieMaker.Commons;

namespace YMM4ColorManagementPlugin.Integration.FileWriter.FrameDelivery
{
    // パイプラインが固定した色・順序・所有権を、標準ファクトリーの Writer に渡す。
    internal sealed class TypedWriterReceiver(IColorVideoFileWriter writer, TimelineRgbSpace route) : IColorManagedVideoFileWriter
    {
        private static readonly ConditionalWeakTable<IColorVideoFileWriter, TypedWriterReceiver> receivers = new();
        private IColorManagementHost? host;
        private IGraphicsDevicesAndContext? graphics;
        private ColorSpace? input;

        internal static TypedWriterReceiver For(IColorVideoFileWriter writer, TimelineRgbSpace route)
        {
            return receivers.GetValue(writer, native => new(native, route));
        }

        public Task Completion => writer.Completion;

        public void Attach(VideoFileWriterColorContext context, CancellationToken cancellationToken)
        {
            ColorManagement.TryGetHost().TryGet(out host);
            var spaces = context.ProjectColor;
            var output = spaces.OutputRgbColor is { } resolved ? PublicRgbDescription.TryDescribe(resolved) : null;
            if (output is null)
            {
                throw new NotSupportedException("Project output cannot be represented by the public RGB contract.");
            }

            input = route == TimelineRgbSpace.ProjectOutput ? output : PublicRgbDescription.TryDescribe(spaces.WorkingColor)
                ?? throw new NotSupportedException("Timeline color cannot be represented by the public RGB contract.");
            var intent = new ProjectOutputIntent(output, ColorMapping.None, spaces.OutputColor.ReferenceWhiteNits,
                spaces.OutputColor.PeakLuminanceNits);
            if (writer is IWriterHostServices services)
            {
                services.UseHostServices(context);
            }

            writer.PrepareColor(new(route, input, intent, spaces.TimelineHdrTargetPeakNits), cancellationToken);
        }

        internal void WithGraphics(IGraphicsDevicesAndContext devices, Action callback)
        {
            if (graphics is not null)
            {
                throw new InvalidOperationException("Writer bitmap callback reentered.");
            }

            graphics = devices;
            try { callback(); }
            finally { graphics = null; }
        }

        public void WriteVideo(VideoFileWriterFrame frame)
        {
            var expected = frame.Pixels.Info;
            DirectXWriterFrameAccess.BorrowWithRetirement(frame.Pixels, (bitmap, issued, abandon) =>
            {
                RgbWriterFrameValidation.ValidateBorrowedResource(bitmap, issued);
                if (!FrameBorrow.Matches(expected, issued))
                {
                    throw new InvalidDataException("Writer issued frame differs from the current callback.");
                }

                bitmap.GetDpi(out var dpiX, out var dpiY);
                var description = new PixelImageDescription(PixelFormat.Rgba32Float, AlphaMode.Premultiplied,
                    issued.DrawingBounds, ImageTransport.MaterializedSurface, DrawPrecision.Float32,
                    PixelFormat.Rgba32Float, dpiX, dpiY);
                var update = new ColorUpdateId((ulong)issued.Frame.Source.LocalId, (ulong)issued.Frame.UpdateSequence);
                try
                {
                    using var scope = new WriterBitmapBorrow(host, graphics!, bitmap, description, input!, update,
                        issued, frame.FrameIndex, frame.Sequence, abandon);
                    writer.WriteColorManagedVideo(new(scope));
                }
                catch (Exception failure)
                {
                    try { abandon(); }
                    catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                    throw;
                }
            });
        }

        public void InputClosed()
        {
            // 標準側の受付が閉じた後、処理器の仕上げは FinalizeOutput から一度だけ呼ぶ。
        }

        public void FinalizeOutput() => writer.CompleteInput();
        public void CommitOutput() => writer.CommitOutput();
        public void AbortOutput(Exception? error) => writer.AbortOutput(error);
        public void Dispose() => writer.Dispose();
    }
}

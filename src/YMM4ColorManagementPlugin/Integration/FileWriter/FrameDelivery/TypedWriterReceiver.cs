using System.IO;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Writers;
using YukkuriMovieMaker.Commons;

namespace YMM4ColorManagementPlugin.Integration.FileWriter.FrameDelivery
{
    // パイプラインが固定した色・順序・所有権を、標準ファクトリーの Writer に渡す。
    internal sealed class TypedWriterReceiver(IColorVideoFileWriter writer, TimelineRgbSpace route, int fps) : IColorManagedVideoFileWriter
    {
        private static readonly ConditionalWeakTable<IColorVideoFileWriter, TypedWriterReceiver> receivers = new();
        private IGraphicsDevicesAndContext? graphics;
        private ColorSpace? input;
        private RgbWriterFrameValidation? validation;

        internal static TypedWriterReceiver For(IColorVideoFileWriter writer, TimelineRgbSpace route, int fps)
        {
            return receivers.GetValue(writer, native => new(native, route, fps));
        }

        public Task Completion => writer.Completion;

        public void Attach(VideoFileWriterColorContext context, CancellationToken cancellationToken)
        {
            var spaces = context.ProjectColor;
            var intent = DescribeOutput(spaces);
            input = route == TimelineRgbSpace.ProjectOutput ? intent.Space : PublicRgbDescription.TryDescribe(spaces.WorkingColor)
                ?? throw new NotSupportedException("Timeline color cannot be represented by the public RGB contract.");
            validation = new(fps);
            writer.PrepareColor(new(route, input, intent, spaces.TimelineHdrTargetPeakNits), cancellationToken);
        }

        internal static ProjectOutputIntent DescribeOutput(ProjectColorContext spaces)
        {
            var output = spaces.OutputRgbColor is { } resolved ? PublicRgbDescription.TryDescribe(resolved) : null;
            return new(output ?? throw new NotSupportedException("Project output cannot be represented by the public RGB contract."),
                ColorMapping.None, spaces.OutputColor.ReferenceWhiteNits, spaces.OutputColor.PeakLuminanceNits);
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

                validation!.Validate(issued, frame.FrameIndex);
                bitmap.GetDpi(out var dpiX, out var dpiY);
                var description = new ColorSurfaceDescription(PixelFormat.Rgba32Float, AlphaMode.Premultiplied,
                    issued.Storage.Width, issued.Storage.Height, new(dpiX, dpiY), issued.DrawingBounds);
                var update = new ColorUpdateId((ulong)issued.Frame.Source.LocalId, (ulong)issued.Frame.UpdateSequence);
                var info = new ColorGraphInfo(new(new RgbFrameColor(input!), ColorOrigin.Known, description.Alpha,
                    DrawPrecision.Float32, description.Dpi), update);
                using var scope = new WriterBitmapBorrow(graphics!, bitmap, description, info);
                try
                {
                    writer.WriteColorManagedVideo(new(scope));
                    validation.Commit(issued, frame.FrameIndex);
                }
                // 借用前に前フレームの失敗を通知した場合、今回の面は Writer から参照されていない。
                catch (Exception failure) when (scope.BitmapAccessed)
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

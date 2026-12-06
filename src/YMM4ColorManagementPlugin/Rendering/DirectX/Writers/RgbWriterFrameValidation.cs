// 書き出し側で画素の寸法・色とフレームの順序を検証し、受理したフレームだけを後続の比較に使う。
using System.IO;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YukkuriMovieMaker.Commons;
namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers
{
    internal sealed class RgbWriterFrameValidation(VideoFileWriterColorContext context, int width, int height, int fps, bool useProjectOutput = false)
    {
        internal static void ValidateBorrowedResource(Vortice.Direct2D1.ID2D1Bitmap1 bitmap, ColorFrameInfo issued)
        {
            using var surface = bitmap.Surface;
            using var texture = surface.QueryInterface<Vortice.Direct3D11.ID3D11Texture2D>();
            using var device = texture.Device;
            if (device.NativePointer.ToInt64() != issued.Context.DeviceId)
            {
                throw new InvalidDataException("Writer resource differs from its issued device.");
            }
        }
        private ColorFrameInfo? prior;
        private int priorIndex;
        internal void Validate(ColorFrameInfo h, int frameIndex, long frameSequence, long expectedSequence)
        {
            var expected = useProjectOutput ? context.ProjectColor.OutputRgbColor
                ?? throw new InvalidDataException("The writer project output color is unavailable.") : context.ProjectColor.WorkingColor;
            var stage = useProjectOutput ? FrameStage.RequestedRgb : FrameStage.WorkingRgb;
            if (frameSequence != expectedSequence || h.Stage != stage || h.PixelFormat != PixelFormat.Rgba32Float || h.Precision != DrawPrecision.Float32 || h.Storage.Width != width || h.Storage.Height != height || h.Frame.Position != FrameTime.FrameToTime(frameIndex, fps) || h.Frame.Root.HostGeneration != context.ProjectColor.Project.HostGeneration || !RgbFrameDescriptionResolver.HasSameFrozenColor(h.Color, expected))
            {
                throw new InvalidDataException("Writer frame differs from the attached RGB or standard input time.");
            }

            if (prior is { } p && (frameIndex != checked(priorIndex + 1) || h.Frame.Source != p.Frame.Source || h.Frame.Root != p.Frame.Root || h.Context != p.Context || h.Frame.Generation <= p.Frame.Generation || h.Frame.UpdateSequence <= p.Frame.UpdateSequence || h.Resource.OwnerId != p.Resource.OwnerId || h.Resource.Generation <= p.Resource.Generation || h.Frame.Position <= p.Frame.Position))
            {
                throw new InvalidDataException("Writer frame sequence or resource generation changed.");
            }

        }

        internal void Commit(ColorFrameInfo issued, int frameIndex)
        {
            prior = issued;
            priorIndex = frameIndex;
        }
    }
}

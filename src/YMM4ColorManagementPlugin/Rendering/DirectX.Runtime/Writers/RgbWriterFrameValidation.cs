// 書き出し側で画素の寸法・色とフレームの順序を検証し、受理したフレームだけを後続の比較に使う。
using System.IO;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YukkuriMovieMaker.Commons;
namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers
{
    internal sealed class RgbWriterFrameValidation(int fps)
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
        // WriterSession が発行順、色、寸法、ルートと連番を検証済み。
        internal void Validate(ColorFrameInfo h, int frameIndex)
        {
            if (h.Frame.Position != FrameTime.FrameToTime(frameIndex, fps))
            {
                throw new InvalidDataException("Writer frame differs from the standard input time.");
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

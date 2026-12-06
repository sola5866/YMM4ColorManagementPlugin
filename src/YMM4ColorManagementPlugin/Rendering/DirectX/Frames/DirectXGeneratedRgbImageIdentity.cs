using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>現在のネイティブ画像を識別します。識別子は画像の寿命を延長しません。</summary>
    internal sealed class DirectXGeneratedRgbImageIdentity : IGeneratedRgbImageIdentity
    {
        private readonly nint pointer;

        public DirectXGeneratedRgbImageIdentity(ID2D1Image output)
        {
            ArgumentNullException.ThrowIfNull(output);
            pointer = output.NativePointer;
            if (pointer == 0)
            {
                throw new ObjectDisposedException(nameof(output));
            }
        }

        public bool Matches(ID2D1Image? output) => output?.NativePointer == pointer;
    }
}

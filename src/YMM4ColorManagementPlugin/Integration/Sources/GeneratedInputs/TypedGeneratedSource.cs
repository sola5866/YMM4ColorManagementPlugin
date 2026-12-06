using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;

namespace YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs
{
    // 既存の標準ソース観測と更新の記録を共有する。借用の所有権は親のグラフへ渡す。
    internal sealed class TypedGeneratedSource(IColorGeneratedSource source) : IGeneratedRgbSource
    {
        private long revision;
        private (YMM4ColorManagementPlugin.PluginApi.ColorSpace Space, AlphaMode Alpha, SourceRgbDescription Description)? cachedColor;

        public GeneratedRgbSourceOutput? CurrentRgbOutput { get; private set; }

        internal void Complete(ID2D1Image? current, bool empty, Action<FrameLease>? retain)
        {
            var frames = source.ColorOutputs;
            if (frames.Count == 0 && (empty || current?.NativePointer is null or 0))
            {
                var identity = current is { NativePointer: not 0 } ? new DirectXGeneratedRgbImageIdentity(current) : null;
                CurrentRgbOutput = GeneratedRgbSourceOutput.Empty(checked(++revision), identity);
                return;
            }
            if (frames.Count != 1 || empty || current?.NativePointer is null or 0 || retain is null)
            {
                throw new InvalidOperationException("generated-rgb-output-not-current");
            }

            var output = frames[0];
            if (output.Frame is null || output.StandardImage?.NativePointer != current.NativePointer ||
                output.Frame.GetDrawableImage().NativePointer != current.NativePointer || output.Frame.Frame.ColorSpace is not { } space)
            {
                throw new InvalidOperationException("generated-rgb-output-not-current");
            }

            var alpha = output.Frame.Frame.Pixels.Description.AlphaMode;
            var color = cachedColor is { } cached && cached.Space == space && cached.Alpha == alpha
                ? cached.Description : PublicSourceColor.Describe(space, alpha);
            var candidate = new GeneratedRgbSourceOutput(checked(++revision), new DirectXGeneratedRgbImageIdentity(current), color);
            retain(output.Frame);
            cachedColor = (space, alpha, color);
            CurrentRgbOutput = candidate;
        }
    }
}

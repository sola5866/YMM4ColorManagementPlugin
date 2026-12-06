// 一回のネイティブ Draw が参照する表示先を固定し、補正画像を使った場合は EndDraw の成否に応じて資源を返す。
using System.Diagnostics;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.Presentation;

namespace YMM4ColorManagementPlugin.Preview.Rendering
{
    internal sealed class StandardDrawCall
    {
        internal static Action<bool>? DrawnForTests;

        internal readonly object Player;
        private readonly object root;
        private readonly Func<object, object?> readSource;
        private readonly PlayerDisplay display;
        private readonly PlayerDisplay.Display observation;
        private readonly IGraphicsDevicesAndContext graphics;
        private StandardIccDraw? corrected;
        private bool read, bound;
        internal Result? End;

        internal StandardDrawCall(object player, object root, IGraphicsDevicesAndContext graphics, PlayerDisplay display,
            Func<object, object?> readSource)
        {
            Player = player;
            this.root = root;
            this.readSource = readSource;
            this.display = display;
            this.graphics = graphics;
            observation = display.Current;
        }

        internal ID2D1Image Read(ID2D1Image image, bool correctSrgb = true)
        {
            if (read || !ReferenceEquals(readSource(Player), root))
            {
                throw new InvalidOperationException("The native preview video source changed during Draw.");
            }

            read = true;
            if (!correctSrgb || image.NativePointer == 0)
            {
                return image;
            }

            try
            {
                corrected = display.Rent(root, graphics, observation);
            }
            catch (Exception error) when (error is SharpGenException or ArgumentException or NotSupportedException)
            {
                Trace.WriteLine($"Standard preview ICC unavailable before Draw: {error.Message}");
            }
            if (corrected is null)
            {
                return image;
            }

            var output = corrected.Bind(image);
            bound = true;
            return output;
        }

        internal void Complete(bool nativeSuccess) => Complete(nativeSuccess, nativeSuccess);

        internal void Complete(bool nativeSuccess, bool endDrawSucceeded)
        {
            if (corrected is not null)
            {
                display.Return(corrected, submitted: endDrawSucceeded && bound);
            }

            if (read && nativeSuccess)
            {
                display.Complete(root, observation);
                DrawnForTests?.Invoke(bound);
            }
        }
    }
}

// ホストが未接続か画像を辞退した場合に標準 WIC へ進む。接続準備中と拒否は呼び出し側へ通知する。
using YMM4ColorManagementPlugin.FileSource.WIC.Publication;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.FileSource.WIC.Planning;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.Features;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Connection
{
    internal static class ImageInputConnection
    {
        private static readonly OptionalColorManagementFeature<
            Func<IImageFileSourcePlugin, IGraphicsDevicesAndContext, string, (bool Accepted, ID2D1Bitmap? Bitmap)>> connection =
            new("image-input", 1, "ymm4");

        private static readonly OptionalColorManagementFeature<Func<string, object?>> colorTransform = new("color-transform", 2, "ymm4");

        private static Func<string, int, string, (object? Execute, string? Reason)>? prepareIcc;

        internal static void Prepare()
        {
            connection.Prepare();
            colorTransform.Prepare();
            if (Volatile.Read(ref prepareIcc) is null && colorTransform.Current.Endpoint is { } capabilities)
            {
                Volatile.Write(ref prepareIcc, capabilities("input-to-canonical") as
                    Func<string, int, string, (object? Execute, string? Reason)>);
            }
        }

        internal static (string Route, object? Execute, string? Reason) Plan(DecodedImageColorFacts facts, string target)
            => ImageColorInterpretation.SelectRenderRoute(facts, target, Volatile.Read(ref prepareIcc), colorTransform.Current.Reason);

        internal static ID2D1Bitmap? Create(WICImageFileSourcePlugin plugin, IGraphicsDevicesAndContext devices, string path)
        {
            var feature = connection.Current;
            if (feature.Status is "pending" or "blocked")
            {
                throw new InvalidOperationException(feature.Reason ?? "Color management image input is not available yet.");
            }

            return StandardImageOutput.Create(devices, path);
        }
    }
}

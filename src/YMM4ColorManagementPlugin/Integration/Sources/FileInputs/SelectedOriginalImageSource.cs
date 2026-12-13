using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileInputs
{
    internal sealed class SelectedOriginalImageSource : IOriginalImageSourceParticipant
    {
        public ParticipantDescriptor Descriptor { get; } = new(new("ymm4-independent-image-source", PluginRole.ImageSource),
            PluginApiContract.CanonicalContractId, "1.0.0");

        internal const string Unsupported = "original-image-unsupported";
        public int OriginalImageCapabilityRevision => 1;

        internal static IOriginalImageLease? Acquire(IOriginalImageFileSource source, OriginalImageReadRequest request)
        {
            PluginApiContract.RequireCompatibleAssembly(source.GetType());
            IOriginalImageLease? image = null;
            try
            {
                request.Cancellation.ThrowIfCancellationRequested();
                if (!source.TryAcquireOriginalImage(request, out image))
                {
                    return null;
                }

                request.Cancellation.ThrowIfCancellationRequested();
                var acquired = image ?? throw new InvalidOperationException("original-image-missing");
                image = null;
                return acquired;
            }
            finally { image?.Dispose(); }
        }

        public bool TryAcquireOriginalImage(OriginalImageReadRequest request, out IOriginalImageLease? image, out string reason)
        {
            // 標準 WIC の出力と同じ画像を提供できると明示した入力に限る。
            foreach (var source in PluginLoader.ImageFileSourcePlugins.OfType<IStandardWicOriginalImageSource>())
            {
                if (Acquire(source, request) is { } acquired)
                {
                    image = acquired;
                    reason = "original-image-acquired";
                    return true;
                }
            }

            image = null;
            reason = Unsupported;
            return false;
        }
    }
}

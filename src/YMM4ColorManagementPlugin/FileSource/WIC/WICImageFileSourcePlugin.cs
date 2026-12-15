using System.Globalization;
using YMM4ColorManagementPlugin.FileSource.WIC.Localization;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Wic;
using YMM4ColorManagementPlugin.FileSource.WIC.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.WIC.Publication;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.WIC
{
    [PluginOrder(int.MaxValue)]
    public sealed class WICImageFileSourcePlugin : IStandardWicOriginalImageSource, ILocalizePlugin
    {
        public static string DisplayName => FileSourceResources.PluginName;
        public string Name => DisplayName;
        public void SetCulture(CultureInfo cultureInfo)
        {
            FileSourceResources.Culture = cultureInfo ?? throw new ArgumentNullException(nameof(cultureInfo));
        }

        public ID2D1Bitmap? CreateBitmap(IGraphicsDevicesAndContext devices, string filePath)
        {
            ArgumentNullException.ThrowIfNull(devices);
            if (!OriginalImageMetadataReader.IsSupportedFile(filePath))
            {
                return null;
            }

            try
            {
                return StandardImageOutput.Create(devices, filePath);
            }
            catch (Exception error) when (WicImageReadFailure.IsUnavailableFile(error) ||
                error is WicImageReadFailure.Declined or WicImageReadFailure.StandardDecoderRequired)
            {
                return null;
            }
        }

        public bool TryAcquireOriginalImage(OriginalImageReadRequest request, out IOriginalImageLease? image)
        {
            ArgumentNullException.ThrowIfNull(request);
            image = null;
            request.Cancellation.ThrowIfCancellationRequested();
            if (!OriginalImageMetadataReader.IsSupportedFile(request.FilePath))
            {
                return false;
            }

            try
            {
                using var reader = new WicImageReader();
                using var lease = reader.AcquireFile(request.FilePath, request.Cancellation, new InputMemoryHost().CpuMemory);
                image = lease.TransferOriginal(request);
                return true;
            }
            catch (Exception error) when (WicImageReadFailure.IsUnavailableFile(error) || error is WicImageReadFailure.Declined)
            {
                return false;
            }
            catch (WicImageReadFailure.StandardDecoderRequired error)
            {
                throw new OriginalImageRequiresStandardDecoderException(error.Message, error);
            }
        }
    }
}

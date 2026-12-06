using System.Globalization;
using YMM4ColorManagementPlugin.FileSource.WIC.Localization;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;
using YMM4ColorManagementPlugin.FileSource.WIC.Connection;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.WIC
{
    [PluginOrder(int.MaxValue)]
    public sealed class WICImageFileSourcePlugin : IImageFileSourcePlugin, ILocalizePlugin
    {
        public static string DisplayName => FileSourceResources.PluginName;
        public string Name => DisplayName;
        public void SetCulture(CultureInfo cultureInfo)
        {
            FileSourceResources.Culture = cultureInfo ?? throw new ArgumentNullException(nameof(cultureInfo));
            ImageInputConnection.Prepare();
        }

        public ID2D1Bitmap? CreateBitmap(IGraphicsDevicesAndContext devices, string filePath)
        {
            ArgumentNullException.ThrowIfNull(devices);
            if (!Decoding.Wic.OriginalImageMetadataReader.IsSupportedFile(filePath))
            {
                return null;
            }

            try
            {
                return ImageInputConnection.Create(this, devices, filePath);
            }
            catch (Exception error) when (WicImageReadFailure.IsUnavailableFile(error) ||
                WicImageReadFailure.RequiresStandardWic(error))
            {
                return null;
            }
        }

        // 画像入力の接続を閉じると新規取得を止める。取得済みの原画は、それぞれの借用が返るまで有効。
        public string OriginalImageReaderContract => "ymm4-wic-original-acquisition-v2";
        public object CreateOriginalImageReader() => new Decoding.OriginalImageReader(ImageInputConnection.Plan);
    }
}

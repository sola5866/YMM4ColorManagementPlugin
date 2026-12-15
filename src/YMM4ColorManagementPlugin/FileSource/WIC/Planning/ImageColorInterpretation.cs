using System.IO;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.WIC.Planning.Icc;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Planning
{
    // 取得時の情報から変換経路を決める。WIC や GPU の資源確保と画素のコピーは呼び出し側で行う。
    internal static class ImageColorInterpretation
    {
        internal static DecodedImageColorFacts ResolveOriginal(DecodedImageColorFacts source)
        {
            if (source.IccProfile.Length == 0)
            {
                if (source.ColorModel != ImageDeviceColorModel.Rgb)
                {
                    throw new WicImageReadFailure.StandardDecoderRequired("unprofiled-cmyk-image");
                }

                return source with
                {
                    Authority = ImageColorAuthority.AssumedSrgb
                };
            }
            if (source.OriginalGray)
            {
                throw new WicImageReadFailure.StandardDecoderRequired("gray-image-icc-model-unsupported");
            }
            // ネイティブ処理を始める前に、ICC の構造、タグの境界、対応する TRC と CLUT、
            // プロファイルの版、デバイスの色モデルを既存の検証器で確認する。
            try
            {
                IccInputProfileValidator.ValidateDirect2DImageProfile(source.IccProfile, source.ColorModel);
            }
            catch (Exception error) when (error is InvalidDataException or IccInputProfileUnsupportedException or OverflowException)
            {
                throw new WicImageReadFailure.StandardDecoderRequired(error.Message, error);
            }

            return source with
            {
                Authority = ImageColorAuthority.EmbeddedIcc
            };
        }
    }

}

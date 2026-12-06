using YMM4ColorManagementPlugin.FileSource.WIC.Execution.Memory;
using System.IO;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.WIC.Planning.Icc;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Planning
{
    // 取得時の情報から変換経路を決める。WIC や GPU の資源確保と画素のコピーは呼び出し側で行う。
    internal static class ImageColorInterpretation
    {
        internal static (string Route, object? Execute, string? Reason) SelectRenderRoute(
            DecodedImageColorFacts facts, string target,
            Func<string, int, string, (object? Execute, string? Reason)>? prepare, string? unavailable)
        {
            if (facts.Authority == ImageColorAuthority.AssumedSrgb)
            {
                return ("source-srgb", null, null);
            }

            if (target == "StandardBgra")
            {
                return ("local-standard-icc", null, null);
            }

            if (prepare is null)
            {
                return ("unavailable", null, unavailable ?? "input-icc-transform-unavailable");
            }

            var (execute, reason) = prepare(facts.ColorModel.ToString(), facts.SampleDepth, target);
            return (execute is null ? "unavailable" : "common-icc", execute, reason);
        }

        internal static DecodedImageColorFacts ResolveOriginal(DecodedImageColorFacts source)
        {
            var facts = source.Declarations ?? throw new InvalidDataException("image-acquisition-facts-required");
            if (facts.ExternalProfile)
            {
                throw new NotSupportedException("external-image-icc-unsupported");
            }

            if (facts.IccState == EmbeddedImageIccState.Failed)
            {
                throw WicImageReadFailure.UseStandardWic(new InvalidDataException("embedded-image-icc-acquisition-failed"));
            }

            if (facts.IccState == EmbeddedImageIccState.Absent)
            {
                if (source.ColorModel != ImageDeviceColorModel.Rgb)
                {
                    throw new NotSupportedException("unprofiled-cmyk-image");
                }

                return source with
                {
                    Authority = ImageColorAuthority.AssumedSrgb
                };
            }
            if (source.IccProfile.Length == 0)
            {
                throw WicImageReadFailure.UseStandardWic(new InvalidDataException("embedded-image-icc-empty"));
            }

            if (source.OriginalGray)
            {
                throw new NotSupportedException("gray-image-icc-model-unsupported");
            }
            // ネイティブ処理を始める前に、ICC の構造、タグの境界、対応する TRC と CLUT、
            // プロファイルの版、デバイスの色モデルを既存の検証器で確認する。
            try
            {
                IccInputProfileValidator.ValidateDirect2DImageProfile(source.IccProfile, source.ColorModel);
            }
            catch (InvalidDataException error)
            {
                WicImageReadFailure.UseStandardWic(error);
                throw;
            }

            return source with
            {
                Authority = ImageColorAuthority.EmbeddedIcc
            };
        }
    }

}

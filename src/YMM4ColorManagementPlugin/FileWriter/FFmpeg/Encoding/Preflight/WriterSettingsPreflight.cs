using System.IO;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Resolution;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Preflight
{
    internal static class WriterSettingsPreflight
    {
        internal static bool SelectedEncoderAvailable(WriterConfiguration c, string encoder, FfmpegBinaryProbe.SettingsCache capabilities)
        {
            try
            {
                c = WriterFfmpegRuntime.Resolve(c);
                FfmpegBinaryProbe.RequireSelected(c.FfmpegPath, encoder, EncodingPlanResolver.ResolveOutputTarget(c),
                    c.AudioEnabled ? AudioControl.Encoder(c) : null, settings: capabilities);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return false; }
        }
        internal static void ValidateSelectedBinary(WriterConfiguration c, string profile, FfmpegBinaryProbe.SettingsCache capabilities)
        {
            c = WriterFfmpegRuntime.Resolve(c);
            if (c.VideoEnabled && !c.UseProjectOutput)
            {
                FfmpegBinaryProbe.RequireFormat(EncodingPlanResolver.Resolve(c, new(2, 2, 30, 1, 48000), profile), capabilities);
                return;
            }
            string? videoEncoder = c.VideoEnabled ? EncodingPlanResolver.ResolveEncoder(c, WriterFormatCatalog.Codec(c.Codec)) : null;
            string? audioEncoder = c.AudioEnabled ? AudioControl.Encoder(c) : null;
            FfmpegBinaryProbe.RequireSelected(c.FfmpegPath, videoEncoder, EncodingPlanResolver.ResolveOutputTarget(c), audioEncoder, settings: capabilities);
        }
    }
}

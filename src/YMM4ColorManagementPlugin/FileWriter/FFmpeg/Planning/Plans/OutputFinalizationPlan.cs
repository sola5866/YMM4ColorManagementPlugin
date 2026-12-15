namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    internal enum FastStartStage
    {
        None,
        Encode,
        Mux
    }

    /// <summary>HDR 追記には末尾の moov が必要なため、FastStart は最終ファイルの作成時だけ適用します。</summary>
    internal sealed record OutputFinalizationPlan(string? EncodeFilter, string? CopyFilter,
        bool RequiresHdrPatch, bool RequiresMux, FastStartStage FastStart)
    {
        internal static OutputFinalizationPlan ForAudioOnly(ResolvedOutputTarget target) =>
            new(null, null, RequiresHdrPatch: false, RequiresMux: true,
                FastStart: target.FastStartEnabled ? FastStartStage.Mux : FastStartStage.None);

        internal static OutputFinalizationPlan ForVideo(WriterConfiguration configuration, ResolvedOutputTarget target,
            EncoderFilter filter, DeliveryProfileDescriptor delivery, string range)
        {
            const string hevcChroma = "hevc_metadata=chroma_sample_loc_type=0";
            string? encodeFilter = filter switch
            {
                EncoderFilter.None or EncoderFilter.HevcChromaOnCopy => null,
                EncoderFilter.H264Chroma => "h264_metadata=chroma_sample_loc_type=0",
                EncoderFilter.HevcChroma => hevcChroma,
                EncoderFilter.Av1 => Av1Metadata(delivery, range, configuration.PixelFormat),
                EncoderFilter.Vp9 => "vp9_metadata=color_space=" + (delivery.Matrix == "bt2020nc" ? "bt2020" : "bt709") + ":color_range=" + range,
                _ => throw new ArgumentOutOfRangeException(nameof(filter))
            };

            // HEVC AMF では SPS が VPS より先に届くため、MP4 で順序が整ってから色差位置を設定する。
            string? copyFilter = filter == EncoderFilter.HevcChromaOnCopy ? hevcChroma : null;
            bool patch = configuration.Metadata.IsSet;
            bool mux = configuration.AudioEnabled || target.Container.Token != "mp4" || patch || copyFilter is not null;
            var fastStart = !target.FastStartEnabled ? FastStartStage.None : mux ? FastStartStage.Mux : FastStartStage.Encode;
            return new(encodeFilter, copyFilter, patch, mux, fastStart);
        }

        private static string Av1Metadata(DeliveryProfileDescriptor delivery, string range, string pixelFormat)
        {
            int primary = delivery.Primaries == "bt2020" ? 9 : 1;
            int trc = delivery.Transfer switch
            {
                "smpte2084" => 16,
                "arib-std-b67" => 18,
                "iec61966-2-1" => 13,
                "bt2020-10" => 14,
                _ => 1
            };
            return $"av1_metadata=color_primaries={primary}:transfer_characteristics={trc}:matrix_coefficients={(delivery.Matrix == "bt2020nc" ? 9 : 1)}:color_range={range}"
                + (pixelFormat == "yuv420" ? ":chroma_sample_position=vertical" : "");
        }
    }
}

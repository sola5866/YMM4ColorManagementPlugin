namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>設定とエンコード引数の組み立てで共有するプレビュー要求です。実行資源は保持しません。</summary>
    internal sealed record WriterPreviewRequest(WriterConfiguration Configuration, WriterMedia Media,
        ResolvedEncodingPlan? VideoPlan, ResolvedOutputTarget OutputTarget, int FrameLength);

    /// <summary>設定の解決を依頼したコールバックから返す表示値です。エンコード資源は所有しません。</summary>
    internal sealed record WriterCommandPreview(string Video, string Audio);
}

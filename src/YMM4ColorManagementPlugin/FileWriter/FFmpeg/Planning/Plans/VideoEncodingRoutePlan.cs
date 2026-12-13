namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>ジョブの映像経路と、その判断を診断記録に残すための理由です。</summary>
    internal readonly record struct VideoEncodingRoutePlan(bool IsNative, string Reason);

    /// <summary>最初の入力面で確認する能力です。同一デバイスの確認にはアダプターと世代の一致を含みます。</summary>
    internal readonly record struct NativeEncodingCapabilities(
        bool VerifiedRuntime, bool SameDevice, bool IsWarp, bool SupportsP010, bool SufficientMemory);
}

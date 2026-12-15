namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>ジョブの映像経路と、その判断を診断記録に残すための理由です。</summary>
    internal readonly record struct VideoEncodingRoutePlan(bool IsNative, string Reason, GpuVendor Vendor = GpuVendor.Unknown);

    /// <summary>直接入力に必要なアダプター、面数の上限、GPU メモリの予約条件です。</summary>
    internal readonly record struct NativeInputReservation(
        GpuVendor Vendor, int SurfaceLimit, long Bytes, string Name, bool SufficientMemory)
    {
        internal static NativeInputReservation ForP010(ResolvedEncodingPlan plan, FrameMemoryBudget? budget,
            int inputDepth, GpuVendor vendor, int limit, long encoderBytes, string name)
        {
            long pixels = checked((long)plan.Layout.Width * plan.Layout.Height);
            long bytes = checked(limit * pixels * 3 + encoderBytes);

            // 共通の入力面と色変換面はそれぞれの所有者が予約するため、予算の判定にだけ加える。
            bool fits = budget is { Uma: false } available
                && available.Fits(checked(bytes + (inputDepth + 1) * pixels * 16), 0, 0);
            return new(vendor, limit, bytes, name, fits);
        }
    }

    /// <summary>最初の入力面で確認する能力です。同一デバイスの確認にはアダプターと世代の一致を含みます。</summary>
    internal readonly record struct NativeEncodingCapabilities(
        bool VerifiedRuntime, bool SameDevice, bool IsWarp, bool SupportsP010, bool SufficientMemory);
}

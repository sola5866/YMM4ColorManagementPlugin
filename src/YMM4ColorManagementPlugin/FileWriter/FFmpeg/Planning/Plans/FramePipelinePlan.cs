namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>映像の初期化時に一度だけ取得する、実デバイスの予算と CPU の追加割当目安（バイト）。</summary>
    internal readonly record struct FrameMemoryBudget(long LocalBudget, long LocalUsage, long NonLocalBudget,
        long NonLocalUsage, bool Uma, long CpuAvailable)
    {
        // GPU 予算を取得できない場合は従来の上限を守り、全資源がシステムメモリにあると仮定する。
        internal static FrameMemoryBudget SystemMemoryOnly(long cpuAvailable)
            => new(long.MaxValue, 0, 0, 0, true, cpuAvailable);

        // ほかの処理が同じデバイスを使うため、予算の 5% と 64 MiB の大きい方を残す。
        private static long Free(long budget, long usage)
            => budget <= 0 || usage < 0 || usage >= budget ? 0 : Math.Max(0, budget - usage - Math.Max(64L << 20, budget / 20));

        internal bool Fits(long local, long staging, long packed)
        {
            checked
            {
                if (Uma)
                {
                    // UMA では入力・中間面と読み戻しを同じ領域に数え、CPU 側でも各割当を一度ずつ数える。
                    return local + staging <= Free(LocalBudget, LocalUsage) && local + staging + packed <= CpuAvailable;
                }

                return local <= Free(LocalBudget, LocalUsage) && staging <= Free(NonLocalBudget, NonLocalUsage)
                    && staging + packed <= CpuAvailable;
            }
        }
    }

    /// <summary>ジョブごとに入力面、読み戻し面、送信配列の最大枚数を決めます。</summary>
    internal readonly record struct FramePipelinePlan(int InputDepth, int ReadbackDepth, int PackedDepth, int ByteCount)
    {
        // 単体配置でも枚数を制限する。予算は多重化の目安で、1 枚分の確保可否は実際の予約時に判定する。
        private const long InputBudget = 256L << 20;
        private const long ReadbackBudget = 96L << 20;
        private const long PackedBudget = 96L << 20;

        internal static FramePipelinePlan Create(ResolvedEncodingPlan plan)
        {
            long inputBytes = checked(16L * plan.Media.Width * plan.Media.Height);
            int bytes = plan.Layout.ByteCount;
            int inputs = Depth(InputBudget, inputBytes, 2);
            // 読み戻し中は入力面も保持する。プレーン末尾の余白を含めた確保量で枚数を決める。
            var packed = PackedBufferLayout.Create(ResolvedOutputLayout.Resolve(plan));
            int readbacks = Depth(ReadbackBudget, packed.AllocatedBytes, inputs);
            return new(inputs, readbacks, Depth(PackedBudget, bytes, 3), bytes);
        }

        internal static FramePipelinePlan Create(ResolvedEncodingPlan plan, ResolvedOutputImagePlan image,
            bool standardInput, FrameMemoryBudget? budget)
        {
            // 通常の上限は従来の実測範囲に留める。実機で観測した余裕に応じて枚数を減らす。
            var conservative = Create(plan);
            return budget is { } available ? conservative.Fit(image, standardInput, available) : conservative;
        }

        internal FramePipelinePlan Fit(ResolvedOutputImagePlan image, bool standardInput, FrameMemoryBudget available)
        {
            var candidate = this;
            var layout = PackedBufferLayout.Create(image.Layout);
            checked
            {
                long pixels = (long)image.SourceWidth * image.SourceHeight;
                long input = pixels * (standardInput ? 4 : 16);
                // 色変換の出力は入力形式にかかわらず FP32。ホストが既に保持している借用面は加算しない。
                long fixedBytes = pixels * 16 + PackingAndResizeBytes(image, layout);
                while (!available.Fits(fixedBytes + candidate.InputDepth * input,
                    (long)layout.AllocatedBytes * candidate.ReadbackDepth, (long)candidate.ByteCount * candidate.PackedDepth))
                {
                    if (candidate.MaxDepth == 1)
                    {
                        // 予算は観測時点の目安。最小構成の可否は実際の確保で判断する。
                        break;
                    }

                    candidate = candidate.ReduceTo(candidate.MaxDepth - 1);
                }
            }

            return candidate;
        }

        internal static long PackingAndResizeBytes(ResolvedOutputImagePlan image, PackedBufferLayout buffer)
        {
            var layout = image.Layout;
            long resized = image.RequiresResize ? checked((long)layout.Width * layout.Height * 16 + 16L * (layout.Width + layout.Height)) : 0;
            return checked(buffer.AllocatedBytes + resized + GpuPackingStage.ConstantBytes);
        }

        internal int MaxDepth => Math.Max(InputDepth, Math.Max(ReadbackDepth, PackedDepth));

        internal FramePipelinePlan ReduceTo(int limit) => new(Math.Min(InputDepth, limit), Math.Min(ReadbackDepth, limit),
            Math.Min(PackedDepth, limit), ByteCount);

        private static int Depth(long budget, long bytes, int limit) => (int)Math.Clamp(budget / bytes, 1, limit);
    }
}

using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11
{
    // 専用のコンピュート送信。各段階で元のシェーダー、FP32 の格納領域、フラグを保持する。
    // 保留中の画像、SRV、受理成功はこの所有者の外へ公開しない。
    internal sealed class ColorEncodingRgbBatch(ID3D11DeviceContext1 queue)
    {
        private sealed class Stage(ColorEncodingCandidate candidate, ColorEncodingResources resources)
        {
            internal readonly ColorEncodingCandidate Candidate = candidate;
            internal readonly ColorEncodingResources Resources = resources;
            internal readonly long Epoch = candidate.ValidationEpoch;
            internal bool Submitted;
        }
        private readonly List<Stage> stages = [];
        private bool ended;
        internal void SubmitFirst(ColorEncodingCandidate target, ColorEncodingResources resources, ColorEncodingCandidate source, long epoch)
        {
            if (ended || stages.Count != 0)
            {
                throw new InvalidOperationException("rgb-batch-first-stage-order");
            }

            Submit(target, resources, source, epoch, false);
        }
        internal void SubmitFirst(ColorEncodingCandidate target, ColorEncodingResources resources, ColorEncodingInputCapture source, long epoch)
        {
            if (ended || stages.Count != 0)
            {
                throw new InvalidOperationException("rgb-batch-first-stage-order");
            }

            target.SubmitRgb(queue, resources, source, epoch, this);
            stages.Add(new(target, resources)
            {
                Submitted = true
            });
        }
        internal void SubmitNext(ColorEncodingCandidate target, ColorEncodingResources resources)
        {
            if (ended || stages.Count is < 1 or >= 3 || !stages[^1].Submitted)
            {
                throw new InvalidOperationException("rgb-batch-next-stage-order");
            }

            var previous = stages[^1];
            Submit(target, resources, previous.Candidate, previous.Epoch, true);
        }
        private void Submit(ColorEncodingCandidate target, ColorEncodingResources resources, ColorEncodingCandidate source, long epoch, bool pending)
        {
            if (stages.Any(s => ReferenceEquals(s.Candidate, target)))
            {
                throw new InvalidOperationException("rgb-batch-reused-stage");
            }
            // 直前段の SRV を照合する間、直前段をバッチの最終段のままにする。
            target.SubmitRgb(queue, resources, source, epoch, this, pending);
            stages.Add(new(target, resources)
            {
                Submitted = true
            });
        }
        internal bool IsPendingTail(ColorEncodingCandidate candidate, long epoch)
            => !ended && stages.Count > 0 && stages[^1] is { Submitted: true } tail && ReferenceEquals(tail.Candidate, candidate) && tail.Epoch == epoch;
        internal bool Covers(ColorEncodingCandidate tail, ColorEncodingCandidate earlier)
            => !ended && stages.Count > 0 && stages[^1].Submitted && ReferenceEquals(stages[^1].Candidate, tail)
                && stages.All(s => s.Submitted) && stages.Any(s => ReferenceEquals(s.Candidate, earlier) && s.Epoch == earlier.ValidationEpoch);
        internal void Complete(CancellationToken cancellation)
        {
            if (ended)
            {
                return;
            }

            try
            {
                if (stages.Count == 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    return;
                }
                queue.Flush();
                var tail = stages[^1];
                if (stages.All(s => s.Candidate.CompletionProbeForTests is null))
                {
                    tail.Candidate.ProveQueuedRgb(queue, this, tail.Epoch);
                    foreach (var stage in stages.Take(stages.Count - 1))
                    {
                        stage.Candidate.ProveCoveredRgb(queue, this, stage.Epoch, tail.Candidate);
                    }
                }
                else
                {
                    foreach (var stage in stages.AsEnumerable().Reverse())
                    {
                        stage.Candidate.ProveQueuedRgb(queue, this, stage.Epoch);
                    }
                }
                // フラグを読む前に生成側すべての完了を確認する。後続段階で値が補正されたり消えたりしても、
                // 先に起きた失敗を優先する。
                foreach (var stage in stages)
                {
                    stage.Candidate.AcceptQueuedRgb(queue, this, stage.Epoch, stage.Resources, cancellation);
                }

                cancellation.ThrowIfCancellationRequested();
            }
            finally { ended = true; }
        }
    }
}

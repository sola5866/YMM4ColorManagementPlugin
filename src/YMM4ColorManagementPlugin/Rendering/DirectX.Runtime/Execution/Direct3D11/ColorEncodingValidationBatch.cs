using Vortice.Direct2D1;
using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11
{
    /// <summary>グラフの厳密な検証を受理する内部の境界です。格納領域はネイティブスロットが所有します。
    /// 後段で不正な画素が隠れた場合も、先行段階の検証フラグを優先します。</summary>
    internal sealed class ColorEncodingValidationBatch(ID3D11DeviceContext1 queue)
    {
        private sealed class Stage(ColorEncodingInputCapture capture, ColorEncodingCandidate candidate, bool deferred = false)
        {
            internal readonly ColorEncodingInputCapture Capture = capture;
            internal readonly ColorEncodingCandidate Candidate = candidate;
            internal readonly long Epoch = candidate.ValidationEpoch;
            internal long CaptureEpoch;
            internal bool Captured, Submitted;
            internal readonly bool Deferred = deferred;
        }

        internal void SubmitFollowingEncoding(ID2D1DeviceContext context, ID2D1Image image, ColorEncodingInputCapture capture,
            ColorEncodingCandidate candidate, ColorEncodingResources resources)
        {
            if (ended || stages.Any(s => s.Deferred || ReferenceEquals(s.Candidate, candidate) || ReferenceEquals(s.Capture, capture)))
            {
                throw new InvalidOperationException("color-encoding-following-stage-reused");
            }

            var stage = new Stage(capture, candidate, true);
            stages.Add(stage);
            capture.CaptureQueued(context, queue, image);
            stage.Captured = true;
            stage.CaptureEpoch = capture.SubmissionEpoch;
            candidate.BindQueuedCapture(queue, capture);
            candidate.SubmitFollowingEncoding(queue, resources, capture.InputViewForQueuedExecution(queue), this);
            stage.Submitted = true;
        }
        private readonly List<Stage> stages = [];
        private bool ended;
        internal System.Runtime.ExceptionServices.ExceptionDispatchInfo? DeferredFailure
        {
            get; private set;
        }

        internal void Submit(ID2D1DeviceContext context, ID2D1Image image, ColorEncodingInputCapture capture,
            ColorEncodingCandidate candidate, ColorEncodingResources resources)
        {
            if (ended || stages.Any(s => ReferenceEquals(s.Candidate, candidate) || ReferenceEquals(s.Capture, capture)))
            {
                throw new InvalidOperationException("color-encoding-batch-stage-reused");
            }

            var stage = new Stage(capture, candidate);
            stages.Add(stage);
            capture.CaptureQueued(context, queue, image);
            stage.Captured = true;
            stage.CaptureEpoch = capture.SubmissionEpoch;
            candidate.BindQueuedCapture(queue, capture);
            candidate.SubmitValidation(queue, resources, capture.InputViewForQueuedExecution(queue), this);
            stage.Submitted = true;
        }

        internal bool Covers(ColorEncodingCandidate tail, ColorEncodingCandidate earlier)
        {
            if (ended || stages.Count == 0 || !ReferenceEquals(stages[^1].Candidate, tail) || !stages.All(s => s.Submitted))
            {
                return false;
            }

            return stages.Any(s => ReferenceEquals(s.Candidate, earlier) && s.Epoch == earlier.ValidationEpoch);
        }
        internal bool CoversPendingSnapshot(ID3D11DeviceContext1 exact, ColorEncodingInputCapture capture,
            ColorEncodingCandidate candidate, long epoch)
            => !ended && exact.NativePointer == queue.NativePointer && stages.Count > 0
                && stages[^1] is { Submitted: true, Captured: true, Deferred: false } tail
                && ReferenceEquals(tail.Capture, capture) && ReferenceEquals(tail.Candidate, candidate)
                && tail.CaptureEpoch == epoch && capture.SubmissionEpoch == epoch
                && candidate.IsPendingStrictValidation(exact, this, tail.Epoch, capture, epoch);
        internal void Complete(CancellationToken cancellation)
        {
            if (ended)
            {
                return;
            }

            try
            {
                // 同じキュー上でキャプチャ・コンピュート・フラグのコピーがすべて終わる位置に最終イベントを置く。
                // その後、先行クエリについても個別に完了を確認する。
                queue.Flush();
                var deferred = stages.LastOrDefault(s => s.Deferred);
                var shared = false;
                if (stages.Count > 0 && stages.All(s => s.Submitted && s.Candidate.CompletionProbeForTests is null && s.Capture.CompletionProbeForTests is null))
                {
                    var tail = stages[^1];
                    try
                    {
                        tail.Candidate.ProveQueuedValidation(queue, this, tail.Epoch);
                        shared = true;
                    }
                    catch (Exception error) when (tail.Deferred) { DeferredFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
                    if (shared)
                    {
                        foreach (var stage in stages.Take(stages.Count - 1))
                        {
                            stage.Candidate.ProveCoveredValidation(queue, this, stage.Epoch, tail.Candidate);
                        }
                    }
                }
                if (!shared)
                {
                    foreach (var stage in stages.AsEnumerable().Reverse())
                    {
                        if (stage.Submitted && (!stage.Deferred || DeferredFailure is null))
                        {
                            try
                            {
                                stage.Candidate.ProveQueuedValidation(queue, this, stage.Epoch);
                            }
                            catch (Exception error) when (stage.Deferred) { DeferredFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
                        }
                    }
                }

                foreach (var stage in stages)
                {
                    if (stage.Captured && (!stage.Deferred || DeferredFailure is null))
                    {
                        try
                        {
                            stage.Capture.CompleteQueuedCapture(queue, completedCandidate: stage.Submitted ? stage.Candidate : null);
                        }
                        catch (Exception error) when (stage.Deferred) { DeferredFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
                    }
                }

                foreach (var stage in stages)
                {
                    if (stage.Submitted && !stage.Deferred)
                    {
                        var flags = stage.Candidate.AcceptQueuedValidation(queue, this, stage.Epoch);
                        if (flags != 0)
                        {
                            // この時点で生成側すべての後片付けが安全と確認できている。
                            // 後段の Map が失敗しても、既知の先行段階の拒否を優先する。
                            cancellation.ThrowIfCancellationRequested();
                            throw new InvalidOperationException("color-encoding-invalid-pixels-" + flags);
                        }
                    }
                }

                cancellation.ThrowIfCancellationRequested();
            }
            finally { ended = true; }
        }
    }
}

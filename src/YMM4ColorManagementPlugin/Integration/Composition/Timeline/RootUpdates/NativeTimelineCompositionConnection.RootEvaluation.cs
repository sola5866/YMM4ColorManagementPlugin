using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private sealed record RootGraphEvaluation(FrameSourceHandle Source, NativeWorkingGraphResources Dependencies,
            DirectXTransformOutputLease? QueuedRoot)
        {
            internal TaskCompletionSource<ExceptionDispatchInfo?>? ReturnCompletion;
            internal Exception? ReturnFailure;
        }
        private readonly Dictionary<object, RootGraphEvaluation> graphEvaluations = new(ReferenceEqualityComparer.Instance);

        private bool HasRetainedRootEvaluation(object native)
        {
            lock (gate)
            {
                return graphEvaluations.ContainsKey(native);
            }
        }

        private void RetireRootConsumers(object native, HostObjectId root,
            List<Exception>? closeErrors = null, ICompositeFrameRootRegistration? closingReader = null)
        {
            FrameStamp? queuedRoot = null;
            try
            {
                queuedRoot = CompletePreviousQueuedRoot(native, closingSource: closeErrors is not null);
            }
            catch (Exception error) when (closeErrors is not null) { closeErrors.Add(error); }

            ICompositeFrameRootRegistration? readback = null;
            ExecutionContextStamp context = default;
            bool allowDrawCompletion = false;
            if (closeErrors is null)
            {
                // 要求を一度だけ取り込み、旧フレームを描ける間に読戻しを提出する。
                readback = FindCpuReadbackRoot(native, root, out context);
                readback?.SubmitCpuReads(context);
                // 読戻しの借用は描画完了点を無効にする。発行済みの標準出力も個別に退役する。
                allowDrawCompletion = NativeOutput?.Retire(native) != true;
            }
            else
            {
                RetireClosingRootConsumers(native, closingReader, closeErrors);
            }

            // 評価束は次回更新の受付後、またはソースの正常終了を確認した後で返す。
            var status = host.Frames.DrainNativeGraphUpdates(root, queuedRoot, allowDrawCompletion);
            if (status != CompositeFrameStatus.Success)
            {
                var message = closeErrors is null ? "Previous native timeline update is not retired: "
                    : "Native root graph cannot close before its real consumers retire: ";
                throw new InvalidOperationException(message + status);
            }

            // 旧フレームの更新IDが有効なうちに、提出済みの画素を配信する。
            readback?.CompleteCpuReads(context);
        }

        private FrameStamp? CompletePreviousQueuedRoot(object native, bool closingSource)
        {
            Task<ExceptionDispatchInfo?>? returning;
            DirectXTransformOutputLease? pending = null;
            lock (gate)
            {
                var evaluation = graphEvaluations.GetValueOrDefault(native);
                returning = closingSource ? evaluation?.ReturnCompletion?.Task : null;
                if (returning is null)
                {
                    RequireEvaluationReturnIdle(evaluation);
                    pending = (DirectXTransformOutputLease?)evaluation?.QueuedRoot?.Retain();
                }
            }

            if (returning is not null)
            {
                // 進行中の返却は GPU 退役後に始まっている。終了側は同じ結果を待つ。
                returning.GetAwaiter().GetResult()?.Throw();
                return null;
            }

            using (pending)
            {
                pending?.CompleteQueuedRoot();
                return pending?.Info.Frame;
            }
        }
        private static void RequireEvaluationReturnIdle(RootGraphEvaluation? evaluation)
        {
            if (evaluation?.ReturnCompletion is not null || evaluation?.ReturnFailure is not null)
            {
                throw new InvalidOperationException("The previous root evaluation is returning or isolated.", evaluation.ReturnFailure);
            }
        }

        private void ReleasePreviousItemGraphs(object native) => ReleaseItemGraphs(native, requireClosed: false);

        private void ReleaseClosedItemGraphs(object native) => ReleaseItemGraphs(native, requireClosed: true);

        private void ReleaseItemGraphs(object native, bool requireClosed)
        {
            RootGraphEvaluation? evaluation;
            TaskCompletionSource<ExceptionDispatchInfo?>? ownedReturn = null;
            Task<ExceptionDispatchInfo?> returning;
            lock (gate)
            {
                if (!graphEvaluations.TryGetValue(native, out evaluation))
                {
                    return;
                }

                if (requireClosed && !evaluation.Source.ClosedWithNormalGpuProof)
                {
                    throw new InvalidOperationException("Closed root evaluation has no normal GPU retirement proof.");
                }

                if (!requireClosed || evaluation.ReturnCompletion is null)
                {
                    RequireEvaluationReturnIdle(evaluation);
                    ownedReturn = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    evaluation.ReturnCompletion = ownedReturn;
                }

                returning = evaluation.ReturnCompletion!.Task;
            }

            if (ownedReturn is not null)
            {
                try
                {
                    evaluation.Dependencies.Dispose();
                }
                catch (Exception failure)
                {
                    IsolateRootEvaluation(native, failure);
                }

                lock (gate)
                {
                    var failure = evaluation.ReturnFailure;
                    if (failure is null)
                    {
                        graphEvaluations.Remove(native);
                    }

                    // 待機側も同じ失敗を受け取る。返却結果のタスク自体は正常完了させる。
                    ownedReturn.SetResult(failure is null ? null : ExceptionDispatchInfo.Capture(failure));
                }
            }

            returning.GetAwaiter().GetResult()?.Throw();
        }
        private async Task RetireItemGraphsForTerminal()
        {
            KeyValuePair<object, RootGraphEvaluation>[] evaluations;
            lock (gate)
            {
                evaluations = graphEvaluations.ToArray();
            }

            var failures = new List<Exception>();
            foreach (var evaluation in evaluations)
            {
                try
                {
                    await evaluation.Value.Source.Closure.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    ReleaseClosedItemGraphs(evaluation.Key);
                }
                catch (Exception failure)
                {
                    IsolateRootEvaluation(evaluation.Key, failure);
                    failures.Add(failure);
                }
            }
            if (failures.Count != 0)
            {
                throw new AggregateException("Root graph evaluation retirement failed.", failures);
            }
        }
        private void PreserveItemGraphs(TimelineUpdateScope call, DirectXTransformOutputLease? queuedRoot = null)
        {
            if (!call.HasEvaluationDependencies && queuedRoot is null)
            {
                return;
            }

            lock (gate)
            {
                if (graphEvaluations.ContainsKey(call.Scope.Native))
                {
                    throw new InvalidOperationException("Previous root evaluation authority was not retired.");
                }

                var queued = (DirectXTransformOutputLease?)queuedRoot?.Retain();
                if (queued is not null)
                {
                    call.OwnGraphDependency(queued);
                }

                graphEvaluations.Add(call.Scope.Native, new(call.Scope.Source, call.TakeGraphResources()!, queued));
            }
        }

        private void IsolateRootEvaluation(object native, Exception failure)
        {
            lock (gate)
            {
                if (graphEvaluations.TryGetValue(native, out var evaluation))
                {
                    evaluation.ReturnFailure ??= failure;
                    if (evaluation.ReturnCompletion is null)
                    {
                        // 返却を始めた束は返却側が処理する。失敗した区間は束自身が隔離する。
                        evaluation.Dependencies.Isolate();
                    }
                }
            }

            ProtectItemGraphDisposal(native, failure);
        }

        private void ProtectNativeMutation(NativeTimelineRootScopeConnection.Scope scope, Exception cause)
        {
            foreach (var native in scope.NativeAncestry)
            {
                roots.ProtectNativeDisposal(native, cause);
            }

            RetainAfterFailure();
        }

        private void RetainAfterFailure()
        {
            lock (retentionGate)
            {
                retained.Add(this);
            }
        }

        private readonly ConditionalWeakTable<object, object> closedSources = new();
        private readonly ConditionalWeakTable<object, Task> sourceClosures = new();

        private void CloseSource(object native)
        {
            try
            {
                CloseSourceCore(native);
            }
            catch (Exception failure) when (failure is not NativeRootDisposalDeferredException)
            {
                RootGraphEvaluation? retainedGraph;
                lock (gate)
                {
                    graphEvaluations.TryGetValue(native, out retainedGraph);
                }

                if (retainedGraph is not null)
                {
                    IsolateRootEvaluation(native, failure);
                    host.Frames.CloseSource(retainedGraph.Source);
                }
                else
                {
                    ProtectItemGraphDisposal(native, failure);
                }

                throw;
            }
        }
        private void CloseSourceCore(object native)
        {
            ICompositeFrameRootRegistration? reader;
            lock (gate)
            {
                if (directCompositeParents.ContainsKey(native))
                {
                    throw new NativeRootDisposalDeferredException();
                }

                closedSources.GetValue(native, _ => new());
                admission.Close(native);
                canvases.Remove(native);
                readers.TryGetValue(native, out reader);
            }
            var errors = new List<Exception>();
            RetireRootConsumers(native, host.Identities.Get(native), errors, reader);

            var proofs = new List<Task>();
            try
            {
                Image.CloseRoot(native);
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                proofs.Add(correspondence.CloseSource(native));
            }
            catch (Exception error) { errors.Add(error); }
            lock (gate)
            {
                sourceClosures.GetValue(native, _ => Task.WhenAll(proofs));
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("Native root reader/source close failed.", errors);
            }
        }

        private void RetireClosingRootConsumers(object native, ICompositeFrameRootRegistration? reader, List<Exception> errors)
        {
            try
            {
                NativeOutput?.Retire(native);
                RetireStaticCompositeSnapshot(native, includeRoot: true);
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                RetireStaticEffectSnapshots(native);
            }
            catch (Exception error) { errors.Add(error); }
            if (reader is not null)
            {
                try
                {
                    reader.Dispose();
                    lock (gate)
                    {
                        readers.Remove(native);
                    }
                }
                catch (Exception error) { errors.Add(error); }
            }
        }
        private void SourceDisposed(object native, Exception? failure)
        {
            Task source;
            lock (gate)
            {
                source = sourceClosures.TryGetValue(native, out var proof) ? proof : Task.CompletedTask;
                sourceClosures.Remove(native);
            }
            if (failure is not null)
            {
                // ネイティブ破棄の失敗を先に通知する。後着するソースの証明も個別に観測する。
                RecordFailure(failure);
                Track(source);
                source = Task.FromException(failure);
            }

            Track(host.Graphics!.CloseRootAfter(host.Identities.Get(native), source));
        }
    }
}

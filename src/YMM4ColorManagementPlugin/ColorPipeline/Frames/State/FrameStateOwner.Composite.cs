using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Preview;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        /// <summary>同じルート Update が確定させた参照を、処理結果にかかわらず引き取ります。
        /// メタデータと出力は既存のソース保持元と準備済みのセットに残します。</summary>
        internal void StageCompositeRoot(FrameSourceHandle source, FrameExecutionToken token, ITransformOutputLease owned, CompositeFrameInfo info)
            => StageCompositeRootCore(source, token, owned, info, false);
        // メタデータは公開する。変更可能な格納先は所有スレッドの内部 Draw 要求だけが使える。
        // 公開 Presenter には格納先を返さない。
        internal void StageNativePreviewRoot(FrameSourceHandle source, FrameExecutionToken token, ITransformOutputLease owned, CompositeFrameInfo info)
            => StageCompositeRootCore(source, token, owned, info, true);
        internal void StageNativeSelectedItem(FrameSourceHandle source, FrameExecutionToken token, ITransformOutputLease owned, CompositeFrameInfo info)
            => StageCompositeRootCore(source, token, owned, info, true, FrameStage.ProcessedRgb);
        private void StageCompositeRootCore(FrameSourceHandle source, FrameExecutionToken token, ITransformOutputLease owned, CompositeFrameInfo info, bool nativePreview,
            FrameStage stage = FrameStage.WorkingRgb)
        {
            ArgumentNullException.ThrowIfNull(owned);
            var transferred = false;
            try
            {
                ArgumentNullException.ThrowIfNull(info);
                var header = owned.Info;
                var use = owned.Use;
                if (info.Info.Stage != stage || info.Info.PixelFormat != PixelFormat.Rgba32Float || !FrameBorrow.Matches(info.Info, header))
                {
                    throw new InvalidOperationException("Completed RGB metadata differs from its exact native output.");
                }

                lock (gate)
                {
                    if (RequireRoot(source, token).CompositeInfo is not null)
                    {
                        throw new InvalidOperationException("Completed root already staged.");
                    }
                }

                StageCore(source, token, set =>
                {
                    transferred = true;
                    set.StageManagedRetained(owned, use);
                    // プロバイダーのコールバック後に、セットへ取り込んだヘッダーとメタデータを照合する。
                    // 照合中は実行中の操作がソースの終了を防ぐ。
                    set.RequireCurrentInputHeader(use, info.Info);
                    if (info.ProcessingGeneration <= 0 || header.ColorOrNull is null)
                    {
                        throw new InvalidOperationException("Composite Working RGB color/generation missing");
                    }

                    lock (gate)
                    {
                        var holder = sources[source.Source];
                        if (!IsOperationCurrent(holder, token, set) || holder.CompositeInfo is not null)
                        {
                            throw new InvalidOperationException("Completed root changed during staging.");
                        }

                        holder.CompositeInfo = info;
                        holder.CompositeUse = use;
                        holder.CompositeThread = Environment.CurrentManagedThreadId;
                        holder.NativePreviewComposite = nativePreview;
                    }
                });
            }
            catch (Exception error)
            {
                token.Fault("composite-root-stage-failed");
                if (!transferred)
                {
                    try
                    {
                        owned.Dispose();
                    }
                    catch (Exception cleanup) { RetainFailedComposite(owned); throw new AggregateException(error, cleanup); }
                }

                throw;
            }
        }
        private static readonly object compositeFailureGate = new();
        private static readonly HashSet<ITransformOutputLease> failedCompositeReturns = [];
        private static void RetainFailedComposite(ITransformOutputLease lease)
        {
            lock (compositeFailureGate)
            {
                failedCompositeReturns.Add(lease);
            }
        }
        internal IReadOnlyList<HostObjectId> GetCompositeSources()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return [];
                }

                return sources.Values.Where(IsCompositeAvailable).Select(holder => holder.Handle.Source).ToArray();
            }
        }
        private bool IsCompositeAvailable(Holder holder)
        {
            CloseOnPendingFailure(holder);
            return !holder.Closing && !holder.Updating && holder.InFlight == 0 && holder.CompositeInfo is { } info && holder.CompositeUse is not null
                && holder.SetToken is { IsFaulted: false } token && token.Frame == info.Info.Frame && token.Context == info.Info.Context
                && token.RetirementSucceeded is not false && holder.CurrentSet is { IsPublished: true };
        }
        internal CompositeFrameObservation? ObserveComposite(HostObjectId source)
            => ObserveCompositeCore(source, false);
        internal CompositeFrameObservation? ObserveNativePreview(HostObjectId source)
            => ObserveCompositeCore(source, true);
        internal CompositeFrameMetadata? ObserveCompositeMetadata(HostObjectId source)
        {
            lock (gate)
            {
                if (disposed || !sources.TryGetValue(source, out var holder) || !IsCompositeAvailable(holder))
                {
                    return null;
                }

                return new(holder.Handle, holder.CompositeInfo!, holder.CompositeThread, holder.NativePreviewComposite);
            }
        }
        private CompositeFrameObservation? ObserveCompositeCore(HostObjectId source, bool nativePreview)
        {
            Holder holder;
            PreparedTransformFrameSet set;
            CompositeFrameInfo info;
            IFrameUse use;
            lock (gate)
            {
                if (disposed || !sources.TryGetValue(source, out holder!) || !IsCompositeAvailable(holder) || holder.NativePreviewComposite != nativePreview)
                {
                    return null;
                }

                info = holder.CompositeInfo!;
                use = holder.CompositeUse!;
                set = holder.CurrentSet!;
            }
            var root = set.BorrowPublished(use, info.Info);
            if (root is null)
            {
                return null;
            }

            lock (gate)
            {
                if (disposed || !sources.TryGetValue(source, out var current) || !ReferenceEquals(current, holder) || !IsCompositeAvailable(holder)
                    || !ReferenceEquals(holder.CurrentSet, set) || !ReferenceEquals(holder.CompositeInfo, info))
                {
                    return null;
                }
            }

            return new(holder.Handle, root, info, holder.CompositeThread);
        }
    }
}

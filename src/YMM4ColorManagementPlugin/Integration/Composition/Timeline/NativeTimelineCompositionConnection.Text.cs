// 標準テキストをルート Update の入力として扱い、成功時に確定し、失敗時はルートへ通知する。
using YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.Integration.Sources;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal Action<NativeGeneratedTextObservation>? AfterGeneratedTextForTests { get; set; }

        private IStockLeafUpdateScope? BeginTextSource(object native, ISource source)
        {
            if (correspondence.Current is null || NativeGeneratedTextObservation.ReadItem(native) is not { } item)
            {
                return null;
            }

            var call = RequireCall();
            if (!call.Scope.ContainsItem(item) || !call.UpdatingLeaves.Add(native))
            {
                throw new InvalidOperationException("Native text source update is outside its current item or reentered.");
            }

            try
            {
                call.GeneratedTexts?.Remove(item);
                var observation = NativeGeneratedTextObservation.Begin(native, item, source, call.Scope.ObserveItemResource);
                return new TextSourceCall(this, call, native, observation);
            }
            catch
            {
                call.UpdatingLeaves.Remove(native);
                throw;
            }
        }

        private sealed class TextSourceCall(NativeTimelineCompositionConnection owner, TimelineUpdateScope call, object native,
            NativeGeneratedTextObservation observation) : IStockLeafUpdateScope
        {
            public void Complete()
            {
                if (!ReferenceEquals(owner.RequireCall(), call))
                {
                    throw new InvalidOperationException("Native text source completion changed its current item.");
                }

                observation.Complete(call.HoldPublicFrame);
                (call.GeneratedTexts ??= new(ReferenceEqualityComparer.Instance))[observation.Item] = observation;
                owner.AfterGeneratedTextForTests?.Invoke(observation);
            }

            public void Fault(Exception cause) => call.Scope.Fault(cause);

            public void Dispose() => call.UpdatingLeaves.Remove(native);
        }
    }
}

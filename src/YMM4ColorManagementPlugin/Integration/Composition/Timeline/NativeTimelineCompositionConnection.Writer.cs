using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        [ThreadStatic]
        private static (NativeTimelineCompositionConnection Owner, object Source)? writerCapture;

        // 標準 Render から渡されたルート一つだけを、同じスレッド上の直後の Writer 描画へ渡す。
        internal void UpdateForWriterCapture(object source, Action update)
        {
            if (writerCapture is not null || current.Value is not null)
            {
                throw new InvalidOperationException("Managed Writer root update reentered.");
            }

            writerCapture = (this, source);
            try
            {
                update();
            }
            finally { writerCapture = null; }
        }

        private bool CanPublishWriterGraph(TimelineUpdateScope call)
            => writerCapture is { } capture && ReferenceEquals(capture.Owner, this)
                && ReferenceEquals(capture.Source, call.Scope.Native) && !call.Scope.IsNested
                && call.Scope.Token.Frame.Domain == ExecutionDomain.Export;

        internal void RetireWriterGraph(object source, CompositeFrameInfo expected)
        {
            var status = host.Frames.EndNativeReaderGraph(expected);
            if (status != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("The Writer root graph could not retire: " + status);
            }

            ReleasePreviousItemGraphs(source);
        }
    }
}

using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.Use
{
    internal sealed class FrameUseFactory : IFrameUseFactory
    {
        internal FrameUseOwner Create(FrameStamp frame, ExecutionContextStamp context, Action retired,
            Action<CompletionUnknownReason> unknown, IRetirementHandoff handoff) => new(frame, context, retired, unknown, handoff);
        FrameUseAcquisition IFrameUseFactory.Create(FrameStamp frame, ExecutionContextStamp context, Action notifyConsumerRetired,
            Action<CompletionUnknownReason> notifyCompletionUnknown, IRetirementHandoff producerHandoff)
        {
            var owner = Create(frame, context, notifyConsumerRetired, notifyCompletionUnknown, producerHandoff);
            return new(owner, new InitialReference(owner));
        }
        // 初期参照を閉じる操作は、Dispose を呼んだ回数にかかわらず一度だけ行う。
        private sealed class InitialReference(FrameUseOwner owner) : IDisposable
        {
            private int released;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref released, 1) == 0)
                {
                    owner.Seal();
                }
            }
        }
    }
}

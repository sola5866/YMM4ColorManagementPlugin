using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        // すでに受け付けたルート Update へ完了済みのソースを取り込むための、同期呼び出し中の権限。
        // ここでは別のフレームや GPU の所有者を作らない。
        internal IFrameUpdateReadAuthority AcquireUpdateReadAuthority(FrameSourceHandle source, FrameExecutionToken token)
        {
            ArgumentNullException.ThrowIfNull(token);
            if (!IsCurrent(source, token))
            {
                throw new InvalidOperationException("Root Update authority is no longer current.");
            }

            return new UpdateReadAuthority(this, source, token);
        }
        private sealed class UpdateReadAuthority(FrameStateOwner owner, FrameSourceHandle source, FrameExecutionToken token) : IFrameUpdateReadAuthority
        {
            public FrameStamp Frame => token.Frame;
            public ExecutionContextStamp Context => token.Context;
            public bool IsCurrent => owner.IsCurrent(source, token);
        }
    }
}

using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.PointChains;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Updates
{
    /// <summary>Pipeline の Update 権限が有効な間に、TakeResult 内で候補の画素と色情報を正規化します。</summary>
    internal sealed class ColorFrameEffectUpdateAdapter(IColorFrameEffectParticipant participant,
        DirectXColorFrameSession session, Action<VideoEffectOutput> validateNative,
        bool preserveRepresentations = false, bool canonicalize = true, EffectColorDescription? inputColor = null, EffectFrameRouteSelection? route = null,
        EffectPreviewInputBatch? preview = null, TimelineSourceUsage? pointChainUsage = null) : IManagedEffectParticipant
    {
        public IManagedEffectUpdateScope BeginManagedUpdate(IManagedEffectTransaction transaction)
        {
            var access = session.Open(transaction, participant is IDirectXPointChainParticipant, preserveRepresentations, inputColor, preserveRepresentations && canonicalize, route);
            try
            {
                if (pointChainUsage is { } usage && participant is VideoEffectParticipantBridge
                    { PublicPointChain: { RgbPointChain: not null } pointChain })
                {
                    session.AttachPointChain(access, pointChain, usage);
                }

                var scope = (preview is not null && participant is VideoEffectParticipantBridge bridge
                    ? bridge.BeginColorFrameUpdate(transaction, access, preview)
                    : participant.BeginColorFrameUpdate(transaction, access))
                    ?? throw new InvalidOperationException("Color frame effect returned no scope.");
                return new Scope(scope, access, session, validateNative, canonicalize);
            }
            catch (Exception error)
            {
                try
                {
                    session.CloseUpdate(access);
                }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
        }

        private sealed class Scope(IColorFrameEffectUpdateScope raw, IVideoEffectColorFrames access,
            DirectXColorFrameSession session, Action<VideoEffectOutput> validate, bool canonicalize) : IManagedEffectUpdateScope
        {
            private bool taken, closed;
            public ManagedEffectResult TakeResult()
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (taken)
                {
                    throw new InvalidOperationException("Color frame candidate already taken.");
                }

                taken = true;
                var candidate = raw.TakeCandidate() ?? throw new InvalidOperationException("Color frame candidate absent.");
                try
                {
                    validate(candidate);
                }
                catch (Exception error)
                {
                    try
                    {
                        candidate.Dispose();
                    }
                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                    throw;
                }
                return session.Normalize(access, candidate, canonicalize); // 失敗時も候補の所有権を引き取る。
            }
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                var errors = new List<Exception>();
                try
                {
                    raw.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                try
                {
                    session.CloseUpdate(access);
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0)
                {
                    throw new AggregateException("Color frame scope cleanup failed.", errors);
                }
            }
        }
    }
}

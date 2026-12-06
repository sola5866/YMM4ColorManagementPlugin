using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Updates;
using YMM4ColorManagementPlugin.PluginApi.Bindings.Effects;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using TypedEffectProcessor = YMM4ColorManagementPlugin.Rendering.DirectX.IColorManagedVideoEffectProcessor;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters
{
    internal sealed record ManagedProcessorBinding(HostObjectId Effect, HostObjectId Processor, HostObjectId Factory,
        ManagedEffectProcessorTicket Ticket, IManagedEffectParticipant Participant, NativeEffectGraph? NativeGraph = null) : IDisposable
    {
        internal DirectXColorFrameSession Frames { get; } = new();
        public void Dispose()
        {
            try
            {
                Ticket.Dispose();
            }
            finally
            {
                try
                {
                    Frames.Dispose();
                }
                finally { NativeGraph?.Dispose(); }
            }
        }
        internal EffectExecutionStamp Execution(long input, long presentation, long context)
        {
            if (!Ticket.IsCurrent || Ticket.Session is null || Ticket.Mode != ManagedEffectProcessorMode.ManagedContext)
            {
                throw new InvalidOperationException("Managed native processor session closed or changed mode.");
            }

            return new(Effect.LocalId, Processor.LocalId, Factory.LocalId, Ticket.OperationGeneration, Ticket.HostGeneration, Ticket.OperationGeneration, input, presentation, context);
        }
    }
    /// <summary>機能側が用意したネイティブ処理器とトランザクション機能を受理します。
    /// 同期呼び出しのアダプターは正常に生成できた時点で、元の処理器とチケットの所有権を引き取ります。
    /// 処理器のセッションとトランザクションの実体は Pipeline が管理します。</summary>
    internal static class ManagedEffectProcessorFactory
    {
        internal static OrdinaryEffectProcessorAdapter Create(ParticipantRegistry registry, HostObjectIdentityMap identities,
            IVideoEffect effect, IGraphicsDevicesAndContext graphics, IVideoEffectProcessor original,
            Func<ManagedProcessorBinding, ID2D1Image, EffectDescription, Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult>, NativeEffectUpdateResult> dispatch,
            Action requireCurrent)
        {
            requireCurrent();
            IManagedEffectParticipant participant = original switch
            {
                TypedEffectProcessor typed => new TypedVideoEffectParticipant(typed, graphics),
                IColorManagedVideoEffectProcessor current => new VideoEffectParticipantBridge(current),
                _ => throw new NotSupportedException("Generated timeline requires its managed effect transaction connection capability."),
            };
            PluginApiContract.RequireCompatibleAssembly(original.GetType());
            var effectId = identities.Get(effect);
            var processorId = identities.Get(original);
            var factoryId = identities.Get(graphics);
            var descriptor = new ManagedEffectDescriptor(ManagedEffectContractIds.CapabilityId, ManagedEffectContractIds.StandaloneAssumedSrgb);
            requireCurrent();
            var ticket = registry.OpenProcessor(new(effectId, processorId, factoryId, descriptor, true)
            {
                RequiresColorFrameAccess = participant is IColorFrameEffectParticipant
            });
            try
            {
                var graph = original is IDirectXEffectGraphConversion conversion ? new NativeEffectGraph(conversion) : null;
                var binding = new ManagedProcessorBinding(effectId, processorId, factoryId, ticket, participant, graph);
                _ = binding.Execution(1, 1, 1);
                requireCurrent();
                return new(original, (image, description, native) =>
                {
                    _ = binding.Execution(1, 1, 1);
                    var result = dispatch(binding, image, description, native);
                    _ = binding.Execution(1, 1, 1);
                    return result;
                }, binding, graph is null ? null : () => graph.IsInvokingNative);
            }
            catch (Exception error) { try { ticket.Dispose(); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } throw; }
        }
    }
}

using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Bindings.Effects;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters
{
    /// <summary>ネイティブ処理器と、SDK／Pipeline 側で唯一の処理器セッションとの対応を表します。
    /// 登録を所有せず、チケットの有効期間も延長しません。</summary>
    internal sealed record OrdinaryProcessorBinding(HostObjectId Effect, HostObjectId Processor, HostObjectId Factory, ManagedEffectProcessorTicket Ticket) : IDisposable
    {
        public void Dispose() => Ticket.Dispose();
        internal EffectExecutionStamp Execution(long input, long presentation, long context)
        {
            if (!Ticket.IsCurrent || Ticket.Session is null || Ticket.Mode != ManagedEffectProcessorMode.StandardInheritedRgb)
            {
                throw new InvalidOperationException("Ordinary processor session is no longer current.");
            }

            return new(Effect.LocalId, Processor.LocalId, Factory.LocalId, Ticket.OperationGeneration, Ticket.HostGeneration, Ticket.OperationGeneration, input, presentation, context);
        }
    }
    internal static class OrdinaryEffectProcessorFactory
    {
        /// <summary>アダプターが正常に返るまで、元の処理器は借用扱いです。
        /// 失敗時に返すのは新しく受理されたチケットだけで、元の処理器はファクトリーのフックが解放します。</summary>
        internal static OrdinaryEffectProcessorAdapter Create(ParticipantRegistry registry, HostObjectIdentityMap identities,
            IVideoEffect effect, IGraphicsDevicesAndContext graphics, IVideoEffectProcessor original,
            Func<OrdinaryProcessorBinding, ID2D1Image, EffectDescription, Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult>, OrdinaryEffectProcessorAdapter, NativeEffectUpdateResult> dispatch,
            Action? requireCurrent = null, Func<IColorVideoEffectProcessor, ID2D1Image, ColorEffectContext>? getColorContext = null)
        {
            ArgumentNullException.ThrowIfNull(dispatch);
            var effectId = identities.Get(effect);
            var processorId = identities.Get(original);
            var factoryId = identities.Get(graphics);
            var ticket = registry.OpenWrappedProcessor(new(effectId, processorId, factoryId, new(ManagedEffectContractIds.CapabilityId, ManagedEffectContractIds.StandaloneAssumedSrgb), false));
            try
            {
                var binding = new OrdinaryProcessorBinding(effectId, processorId, factoryId, ticket);
                if (!ticket.IsCurrent || ticket.Mode != ManagedEffectProcessorMode.StandardInheritedRgb || ticket.Session is null)
                {
                    throw new InvalidOperationException("Ordinary native factory has no admitted Host session: " + ticket.DiagnosticReason);
                }

                requireCurrent?.Invoke(); // 元の処理器を引き取る前の失敗では、チケットだけを返す。
                return new(original, (image, description, native, reader) =>
                {
                    if (!ticket.IsCurrent)
                    {
                        throw new InvalidOperationException("Ordinary native processor binding closed.");
                    }

                    var result = dispatch(binding, image, description, native, reader);
                    if (!ticket.IsCurrent)
                    {
                        throw new InvalidOperationException("Ordinary native processor binding closed during Update.");
                    }

                    return result;
                }, binding, getColorContext: getColorContext, getEmptyOutput: getColorContext is null ? null : CreateEmptyOutput);

                ID2D1Image CreateEmptyOutput()
                {
                    var empty = graphics.DeviceContext.CreateCommandList();
                    try
                    {
                        empty.Close();
                        return empty;
                    }
                    catch { empty.Dispose(); throw; }
                }
            }
            catch (Exception error)
            {
                try
                {
                    ticket.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
        }
    }
}

// 一回のネイティブ Update の間だけ使えるグラフ変換を用意し、返された画像が受理した変換の出力か確認する。
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Updates
{
    internal sealed class NativeEffectGraph(IDirectXEffectGraphConversion participant) : IDisposable
    {
        private readonly DirectXEffectGraphConversionRenderer renderer = new();
        internal bool IsInvokingNative
        {
            get; private set;
        }

        internal sealed record Prepared(DirectXEffectGraphConversionPlan Plan, DirectXEffectGraphConversionRenderer.Prepared Conversion)
        {
            internal EffectColorDescription Output => Conversion.Output;
        }

        internal Prepared? Prepare(EffectColorDescription input, EffectColorState color,
            ProjectColorContext project, IColorDefinitionView definitions)
        {
            var plan = participant.PrepareGraphConversion(input, color, project, definitions);
            if (plan is null || renderer.Prepare(input, definitions, plan.Target, plan.ReinterpretInput) is not { } conversion)
            {
                return null;
            }

            return new(plan, conversion);
        }

        internal NativeEffectUpdateResult Update(Prepared prepared, DirectXFrameIdentityOwner identity,
            ID2D1DeviceContext context, ID2D1Image input, EffectDescription description,
            Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult> native, Action<DirectXWorkingGraphNode> ownNode)
        {
            var update = new DirectXEffectGraphUpdate(input.NativePointer, actual =>
            {
                // 同じ色表現では完成画像経路も画素を変換しない。現在のグラフの参照を保持する。
                if (prepared.Conversion.Program is null)
                {
                    return actual.QueryInterface<ID2D1Image>();
                }

                var node = renderer.Create(prepared.Conversion, identity, context, actual);
                ownNode(node);
                return node.RetainImage();
            });
            try
            {
                NativeEffectUpdateResult result;
                var scope = participant.BeginGraphConversion(prepared.Plan, update)
                    ?? throw new InvalidOperationException("Direct effect conversion returned no Update scope.");
                Exception? failure = null;
                try
                {
                    IsInvokingNative = true;
                    update.Open();
                    result = native(input, description);
                }
                catch (Exception error)
                {
                    failure = error;
                    throw;
                }
                finally
                {
                    update.Close();
                    IsInvokingNative = false;
                    try
                    {
                        scope.Dispose();
                    }
                    catch (Exception cleanup) when (failure is not null)
                    {
                        throw new AggregateException("Direct effect Update and scope return both failed.", failure, cleanup);
                    }
                }
                update.RequireOutput(result.Image);
                return result;
            }
            finally { update.Close(); }
        }

        public void Dispose() => renderer.Dispose();
    }
}

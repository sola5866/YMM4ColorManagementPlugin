// エフェクトの型から同梱または外部のカラーマネジメントアダプターを選び、生成や変更の通知を該当する契約へ渡す。
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.Integration.Composition.Adapters;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Effects;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters
{
    internal sealed class SelectedVideoEffectAdapter
    {
        private readonly IPlugin plugin;
        private readonly AdapterMethods methods;
        private readonly bool observesPlacement;
        private static readonly ConditionalWeakTable<Type, AdapterMethods> contracts = new();

        private sealed class AdapterMethods
        {
            internal readonly Type PlacementAdapter;
            internal readonly MethodInfo Create, NotifyProject, MayChangeOutput, NotifyPlacement, RequiresCompletedInput;

            internal AdapterMethods(Type target)
            {
                var adapter = typeof(IColorManagedVideoEffectAdapter<>).MakeGenericType(target);
                PlacementAdapter = typeof(IColorManagedVideoEffectPlacementAdapter<>).MakeGenericType(target);
                Create = adapter.GetMethod(nameof(IColorManagedVideoEffectAdapter<IVideoEffect>.CreateVideoEffectWithContext))!;
                NotifyProject = adapter.GetMethod(nameof(IColorManagedVideoEffectAdapter<IVideoEffect>.NotifyProjectColorContext))!;
                RequiresCompletedInput = adapter.GetProperty(nameof(IColorManagedVideoEffectAdapter<IVideoEffect>.RequiresCompletedInputForFirstUpdate))!.GetMethod!;
                MayChangeOutput = PlacementAdapter.GetMethod(nameof(IColorManagedVideoEffectPlacementAdapter<IVideoEffect>.MayChangeOutput))!;
                NotifyPlacement = PlacementAdapter.GetMethod(nameof(IColorManagedVideoEffectPlacementAdapter<IVideoEffect>.NotifyPlacement))!;
            }
        }

        private SelectedVideoEffectAdapter(IPlugin plugin, Type target)
        {
            this.plugin = plugin;
            methods = contracts.GetValue(target, static type => new(type));
            observesPlacement = methods.PlacementAdapter.IsInstanceOfType(plugin);
        }

        internal static bool HasAdapter(IVideoEffect effect)
            => Find(effect) is not null;

        internal static bool RequiresCompletedInputForFirstUpdate(IVideoEffect effect)
            => Find(effect)?.ReadFirstUpdateRequirement() == true;

        internal bool ReadFirstUpdateRequirement()
        {
            try
            {
                return (bool)Invoke(methods.RequiresCompletedInput, [])!;
            }
            catch (Exception error)
            {
                Log.Default.Write("Color Management: the effect adapter's input requirement could not be read; using completed input.", error);
                return true;
            }
        }

        internal static SelectedVideoEffectAdapter? Find(IVideoEffect effect)
        {
            var target = effect.GetType();
            var selected = ColorManagedAdapterDispatcher.Find(typeof(IColorManagedVideoEffectAdapter<>), target);
            return selected is null ? null : new(selected, target);
        }
        internal IVideoEffectProcessor Create(IVideoEffect effect, IGraphicsDevicesAndContext devices, IVideoEffectProcessor standard,
            bool commonTransformAvailable = true)
            => (IVideoEffectProcessor?)Invoke(methods.Create, [effect, devices, standard, commonTransformAvailable])
                ?? throw new InvalidOperationException("Color-managed effect adapter returned no processor.");
        internal IVideoEffectProcessor CreateOrStandard(IVideoEffect effect, IGraphicsDevicesAndContext devices,
            IVideoEffectProcessor standard, bool commonTransformAvailable)
        {
            try
            {
                return Create(effect, devices, standard, commonTransformAvailable);
            }
            catch (Exception error) when (error is not ColorManagedEffectUnavailableException)
            {
                YukkuriMovieMaker.Commons.Log.Default.Write("Color Management: effect adapter creation failed; retaining the standard processor.", error);
                return standard;
            }
        }
        internal bool MayChangeOutput(IVideoEffect effect, string propertyName)
        {
            if (!observesPlacement)
            {
                return true;
            }

            try
            {
                return (bool)Invoke(methods.MayChangeOutput, [effect, propertyName])!;
            }
            catch (Exception error)
            {
                Log.Default.Write("Color Management: effect edit classification failed; refreshing its successors.", error);
                return true;
            }
        }

        internal void Notify(IVideoEffect effect, VideoEffectPlacementContext? placement)
        {
            if (observesPlacement)
            {
                Invoke(methods.NotifyPlacement, [effect, placement]);
            }
            else
            {
                Invoke(methods.NotifyProject, [effect, placement?.Project]);
            }
        }
        private object? Invoke(MethodInfo method, object?[] arguments)
        {
            try
            {
                return method.Invoke(plugin, arguments);
            }
            catch (TargetInvocationException failure) when (failure.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(failure.InnerException).Throw();
                throw;
            }
        }
    }
}

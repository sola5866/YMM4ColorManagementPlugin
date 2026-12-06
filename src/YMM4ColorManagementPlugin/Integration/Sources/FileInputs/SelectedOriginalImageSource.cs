using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using YMM4ColorManagementPlugin.Integration.Composition.Adapters;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileInputs
{
    // 原画の受付と返却は、標準ファクトリーで選ばれたプロバイダーに対応させる。
    internal sealed class SelectedOriginalImageSource : IOriginalImageSourceParticipant
    {
        private static readonly ConditionalWeakTable<Type, MethodInfo> acquireMethods = new();

        public ParticipantDescriptor Descriptor
        {
            get;
        } = new(new("ymm4-independent-image-source", PluginRole.ImageSource),
            PluginApiContract.CanonicalContractId, "1.0.0");

        public int OriginalImageCapabilityRevision => 1;

        internal static bool Prepare(IEnumerable<IPlugin> plugins)
        {
            var candidates = plugins.ToArray();
            foreach (var plugin in candidates.OfType<IImageFileSourcePlugin>())
            {
                var target = plugin.GetType();
                var contract = typeof(IColorManagedOriginalImageFileSourceAdapter<>).MakeGenericType(target);
                if (ColorManagedAdapterDispatcher.FindEmbedded(target, contract) is not null || candidates.Any(contract.IsInstanceOfType))
                {
                    return true;
                }
            }
            return false;
        }

        internal static bool IsBundledWic(IImageFileSourcePlugin plugin)
        {
            var type = plugin.GetType();
            return type.FullName == "YMM4ColorManagementPlugin.FileSource.WIC.WICImageFileSourcePlugin"
                && type.Assembly.GetName().Name == "YMM4ColorManagementPlugin.FileSource.WIC";
        }

        internal static IPlugin? Find(IImageFileSourcePlugin plugin)
            => ColorManagedAdapterDispatcher.Find(typeof(IColorManagedOriginalImageFileSourceAdapter<>), plugin.GetType());

        internal static IOriginalImageLease? Acquire(IImageFileSourcePlugin plugin, IPlugin adapter, OriginalImageReadRequest request)
        {
            var method = acquireMethods.GetValue(plugin.GetType(), static type =>
                typeof(IColorManagedOriginalImageFileSourceAdapter<>).MakeGenericType(type)
                    .GetMethod(nameof(IColorManagedOriginalImageFileSourceAdapter<IImageFileSourcePlugin>.AcquireOriginal))!);
            try
            {
                return (IOriginalImageLease?)method.Invoke(adapter, [plugin, request]);
            }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }

        public bool TryAcquireOriginalImage(OriginalImageReadRequest request, out IOriginalImageLease? image, out string reason)
        {
            // YMM4 標準 WIC の互換経路には、同じ画像形式を扱う組み込みの原画を使う。
            foreach (var plugin in PluginLoader.ImageFileSourcePlugins)
            {
                var target = plugin.GetType();
                var contract = typeof(IColorManagedOriginalImageFileSourceAdapter<>).MakeGenericType(target);
                if (ColorManagedAdapterDispatcher.FindEmbedded(target, contract) is not { } adapter)
                {
                    continue;
                }

                var candidate = Acquire(plugin, adapter, request);
                if (candidate is ITrustedOriginalImageLease)
                {
                    image = candidate;
                    reason = "original-image-acquired";
                    return true;
                }
                candidate?.Dispose();
            }
            image = null;
            reason = "original-image-unsupported";
            return false;
        }
    }
}

using System.Reflection;
using System.Runtime.ExceptionServices;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Integration.Composition.Adapters
{
    /// <summary>ローダーの初期化後、実際に選ばれた型に対して型引数を確定し、アダプターの契約を選びます。</summary>
    internal static class ColorManagedAdapterDispatcher
    {
        internal static IPlugin? Find(Type adapterContract, Type targetType)
        {
            ArgumentNullException.ThrowIfNull(targetType);
            var closed = adapterContract.MakeGenericType(targetType);
            if (FindEmbedded(targetType, closed) is { } embedded)
            {
                return embedded;
            }

            var select = typeof(ColorManagedAdapterDispatcher).GetMethod(nameof(FindSelected),
                BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(closed);
            try
            {
                return (IPlugin?)select.Invoke(null, null);
            }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }

        internal static IPlugin? FindEmbedded(Type targetType, Type closedContract)
        {
            if (EmbeddedAdapterProvider.Find(targetType, closedContract) is not { } embedded)
            {
                return null;
            }

            if (!closedContract.IsInstanceOfType(embedded))
            {
                throw new InvalidOperationException("The embedded provider returned an incompatible adapter.");
            }

            PluginApiContract.RequireCompatibleAssembly(embedded.GetType());
            return embedded;
        }

        internal static TAdapter? FindSelected<TAdapter>() where TAdapter : class, IPlugin
        {
            if (!PluginLoader.Plugins.OfType<TAdapter>().Any())
            {
                return null;
            }

            var selected = PluginLoader.GetPrimaryPlugin<TAdapter>();
            PluginApiContract.RequireCompatibleAssembly(selected.GetType());
            return selected;
        }
    }
}
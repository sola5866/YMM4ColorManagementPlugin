using System.Reflection;
using System.Runtime.ExceptionServices;
using YMM4ColorManagementPlugin.Integration.Composition.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Integration.FileWriter.Adapters
{
    internal static class SelectedWriterAdapter
    {
        internal static IPlugin? FindWriter(Type targetType)
            => ColorManagedAdapterDispatcher.Find(typeof(IColorManagedVideoFileWriterAdapter<>), targetType);

        internal static bool UseHostProgress(IPlugin selected, IVideoFileWriterPlugin plugin)
            => (bool)Invoke(selected, plugin, "get_" + nameof(IColorManagedVideoFileWriterAdapter<IVideoFileWriterPlugin>.UseHostProgress), [])!;

        internal static object? Invoke(IPlugin selected, IVideoFileWriterPlugin plugin, string method, object?[] args)
        {
            var contract = typeof(IColorManagedVideoFileWriterAdapter<>).MakeGenericType(plugin.GetType());
            try
            {
                return contract.GetMethod(method)!.Invoke(selected, args);
            }
            catch (TargetInvocationException error) when (error.InnerException is not null) { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
        }
    }
}

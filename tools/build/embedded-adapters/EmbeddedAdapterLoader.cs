using System.Reflection;
using System.Runtime.Loader;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Packaging
{
    // 本体と同じロードコンテキストで、本体に格納したアダプターを一度だけ生成する。
    internal sealed class EmbeddedAdapterLoader(Assembly component, string resourceName)
    {
        private readonly Lazy<Assembly> assembly = new(() =>
        {
            using var payload = component.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException("Embedded adapter resource is missing: " + resourceName);
            var context = AssemblyLoadContext.GetLoadContext(component)
                ?? throw new InvalidOperationException("The component has no assembly load context.");
            var loaded = context.LoadFromStream(payload);
            if (loaded.Location.Length != 0)
            {
                throw new InvalidOperationException("Expected an in-memory adapter: " + loaded.Location);
            }

            return loaded;
        });

        internal IPlugin Create(string adapterType, params object[] arguments)
        {
            var type = assembly.Value.GetType(adapterType, throwOnError: true)!;
            return (IPlugin)(Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, arguments, null)
                ?? throw new InvalidOperationException("The embedded adapter could not be created: " + adapterType));
        }
    }
}

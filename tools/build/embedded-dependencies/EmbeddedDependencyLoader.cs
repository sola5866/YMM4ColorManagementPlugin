using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace YMM4ColorManagementPlugin.Packaging
{
    internal static class EmbeddedDependencyLoader
    {
        // コンポーネントのコードが依存 DLL を要求する前に、同じロードコンテキストへ登録する。
#pragma warning disable CA2255
        [ModuleInitializer]
#pragma warning restore CA2255
        internal static void Register()
        {
            var component = typeof(EmbeddedDependencyLoader).Assembly;
            var context = AssemblyLoadContext.GetLoadContext(component)
                ?? throw new InvalidOperationException("The component has no assembly load context.");
            context.Resolving += Resolve;
        }

        private static Assembly? Resolve(AssemblyLoadContext context, AssemblyName requested)
        {
            var component = typeof(EmbeddedDependencyLoader).Assembly;
            string resourceName;
            if (requested.Name == component.GetName().Name + ".resources" && requested.CultureName == "ja-JP")
            {
                resourceName = "EmbeddedDependencies.ja-JP.resources.dll";
            }
            else if (requested.Name == "0Harmony" && string.IsNullOrEmpty(requested.CultureName))
            {
                resourceName = "EmbeddedDependencies.0Harmony.dll";
            }
            else
            {
                return null;
            }

            using var payload = component.GetManifestResourceStream(resourceName);
            return payload is null ? null : context.LoadFromStream(payload);
        }
    }
}

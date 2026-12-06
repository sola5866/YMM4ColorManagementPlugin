using System.Reflection;
using System.Runtime.CompilerServices;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Integration.Composition.Adapters
{
    internal static class EmbeddedAdapterProvider
    {
        private const string MetadataKey = "YMM4ColorManagementPlugin.AdapterProvider.v1";
        private static readonly ConditionalWeakTable<Assembly, Provider> providers = new();

        internal static IPlugin? Find(Type target, Type contract)
        {
            var provider = providers.GetValue(target.Assembly, static assembly => new(assembly));
            var byContract = provider.Targets.GetValue(target, static _ => new());
            var selection = byContract.GetValue(contract, key => new(() => provider.Create?.Invoke(target, key)));
            return selection.Value;
        }

        private sealed class Provider(Assembly assembly)
        {
            internal readonly Func<Type, Type, IPlugin?>? Create = ReadProvider(assembly);
            internal readonly ConditionalWeakTable<Type, ConditionalWeakTable<Type, Lazy<IPlugin?>>> Targets = new();
        }

        private static Func<Type, Type, IPlugin?>? ReadProvider(Assembly assembly)
        {
            var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .SingleOrDefault(attribute => attribute.Key == MetadataKey);
            if (metadata is null)
            {
                return null;
            }

            var provider = assembly.GetType(metadata.Value!, throwOnError: true)!;
            var method = provider.GetMethod("Create", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly,
                [typeof(Type), typeof(Type)]);
            if (method?.ReturnType != typeof(IPlugin))
            {
                throw new InvalidOperationException("The embedded provider must expose IPlugin Create(Type target, Type contract).");
            }

            return method.CreateDelegate<Func<Type, Type, IPlugin?>>();
        }
    }
}

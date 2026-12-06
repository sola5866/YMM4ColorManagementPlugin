using System.Reflection;
using System.Runtime.CompilerServices;

namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    public static class PluginApiContract
    {
        public const int Major = 1;
        public const int Minor = 0;
        public const string CanonicalContractId = "ymm4-linear-bt2020-100nit-premultiplied-v1";

        private const string DirectXAssembly = "YMM4ColorManagementPlugin.Rendering.DirectX";
        private static readonly AssemblyName CurrentSdk = typeof(PluginApiContract).Assembly.GetName();
        private static readonly ConditionalWeakTable<Assembly, SdkReferenceCheck> referenceChecks = new();

        /// <summary>参加型と基底型が参照する SDK・DirectX アセンブリのバージョンを、現在の SDK と照合します。</summary>
        internal static void RequireCompatibleAssembly(Type participantType)
        {
            for (Type? type = participantType; type is not null && type != typeof(object); type = type.BaseType)
            {
                var check = referenceChecks.GetValue(type.Assembly,
                    static assembly => new(HasCompatibleReference(assembly.GetReferencedAssemblies())));
                if (!check.Compatible)
                {
                    throw new NotSupportedException($"Color management SDK version mismatch in {type.Assembly.GetName().Name}. Rebuild with SDK {Major}.{Minor}.");
                }
            }
        }

        internal static bool HasCompatibleReference(IEnumerable<AssemblyName> references)
            => references.All(reference => !IsSdkAssembly(reference.Name) || reference.Version == CurrentSdk.Version);

        private static bool IsSdkAssembly(string? name)
            => string.Equals(name, CurrentSdk.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, DirectXAssembly, StringComparison.OrdinalIgnoreCase);

        private sealed record SdkReferenceCheck(bool Compatible);
    }
}

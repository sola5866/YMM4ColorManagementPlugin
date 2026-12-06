using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks
{
    // ネイティブメソッドが実際に渡すデリゲートをメタデータから特定する。
    // 生成名、トークン、アセンブリ識別子に依存せず、ネイティブコードも実行しない。
    internal static class NativeDelegateResolver
    {
        internal static bool IsDefaultAssembly(Assembly assembly, string name)
            => assembly.GetName().Name == name && !string.IsNullOrEmpty(assembly.Location)
                && System.IO.Path.GetFullPath(assembly.Location).Equals(System.IO.Path.GetFullPath(System.IO.Path.Combine(
                    YukkuriMovieMaker.Commons.AppDirectories.AppDirectory, name + ".dll")), StringComparison.OrdinalIgnoreCase)
                && YukkuriMovieMaker.Plugin.PluginAssemblyLoader.Assemblies.Any(candidate => ReferenceEquals(candidate, assembly));
        internal static MethodBase Body(MethodBase method)
        {
            if (method.GetCustomAttribute<AsyncStateMachineAttribute>() is { } state)
            {
                method = state.StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? throw new NotSupportedException("Native async body unavailable.");
            }

            return method;
        }
        internal static IReadOnlyList<CodeInstruction> Instructions(MethodBase method) => PatchProcessor.GetOriginalInstructions(Body(method)).ToArray();
        internal static void RequireUnpatched(MethodBase method)
        {
            if (Harmony.GetPatchInfo(method)?.Owners.Count > 0)
            {
                throw new NotSupportedException("Foreign patch on inspected native dependency: " + method);
            }
        }

        internal static MethodInfo[] Targets(MethodBase method)
            => Instructions(method).Where(c => c.opcode == OpCodes.Ldftn && c.operand is MethodInfo)
                .Select(c => (MethodInfo)c.operand).Distinct().ToArray();

        internal static MethodInfo UniqueTarget(MethodBase method, Func<MethodInfo, bool> predicate, string boundary)
        {
            var found = Targets(method).Where(predicate).ToArray();
            return found.Length == 1 ? found[0] : throw new NotSupportedException("Native delegate is missing or ambiguous: " + boundary);
        }
    }
}

using System.Reflection;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate
{
    internal static class NativeTimelinePatchChecks
    {
        public static bool IsSourceUpdateCallback(MethodBase target, MethodInfo callback, string kind, string owner) =>
            TimelineRootUpdateConnection.IsUpdateCallback(target, callback, kind, owner) ||
            TimelineItemUpdateConnection.IsUpdateCallback(target, callback, kind, owner) ||
            TimelineBackgroundConnection.IsUpdateCallback(target, callback, kind, owner);
        internal static bool HasForeignSourceUpdatePatch(MethodBase target)
        {
            var info = HarmonyLib.Harmony.GetPatchInfo(target);
            if (info is null)
            {
                return false;
            }

            foreach (var (patches, kind) in new[] { (info.Prefixes, "Prefix"), (info.Postfixes, "Postfix"), (info.Transpilers, "Transpiler"), (info.Finalizers, "Finalizer") })
            {
                foreach (var patch in patches)
                {
                    if (patch.before.Length != 0 || patch.after.Length != 0)
                    {
                        return true;
                    }

                    if (HarmonyLib.Harmony.GetPatchInfo(patch.PatchMethod) is { } changed && changed.Prefixes.Concat(changed.Postfixes).Concat(changed.Transpilers).Concat(changed.Finalizers).Any())
                    {
                        return true;
                    }

                    if (IsSourceUpdateCallback(target, patch.PatchMethod, kind, patch.owner))
                    {
                        continue;
                    }

                    if (!IsIndependentObserver(patch.PatchMethod, kind))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        internal static bool IsIndependentObserver(MethodInfo method, string kind) =>
            kind is "Prefix" or "Postfix" or "Finalizer" && method.IsStatic && !method.IsGenericMethod && method.ReturnType == typeof(void) &&
            method.GetParameters().All(p => !p.ParameterType.IsByRef || p.Name == "__state") &&
            method.GetParameters().All(p => p.Name is "__instance" or "__state" or "__exception" or "__0" or "__1" or "__runOriginal");
        internal static bool IsIndependentTaskTranspiler(MethodInfo method) => method.IsStatic && !method.IsGenericMethod &&
            method.ReturnType == typeof(IEnumerable<HarmonyLib.CodeInstruction>) && method.GetParameters() is [{ ParameterType: var input }] && input == typeof(IEnumerable<HarmonyLib.CodeInstruction>);
    }
}

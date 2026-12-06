using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HarmonyLib;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;

namespace YMM4ColorManagementPlugin.Preview.Ymm4Connections.InternalHooks.RenderTargets
{
    // YMM4 の提示面だけを扱う。どの表示条件でどの形式を使うかは登録側が決める。
    internal sealed class NativePreviewTargetConnection(INativePreviewTargetCallbacks callbacks, Action requireAdmission) : INativePreviewTargetRegistration
    {
        private static readonly object gate = new();
        private static NativePreviewTargetConnection? current;
        private static readonly Type playerType = typeof(YukkuriMovieMaker.Project.Project).Assembly.GetType(
            "YukkuriMovieMaker.Player.TimelineVideoPlayer", true)!;
        private static readonly FieldInfo renderTarget = AccessTools.Field(playerType, "renderTarget");
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Preview.Target." + Guid.NewGuid().ToString("N"));
        private readonly List<(MethodBase Target, MethodInfo Patch)> patches = [];
        private readonly ConditionalWeakTable<object, Target> targets = new();
        private bool disposed;

        private sealed class Target
        {
            internal readonly int Thread = Environment.CurrentManagedThreadId;
            internal long? Generation;
        }

        internal static NativePreviewTargetConnection? Current => Volatile.Read(ref current);
        internal INativePreviewTargetCallbacks Callbacks { get; } = callbacks;
        internal void Track(object target) => targets.GetValue(target, static _ => new());
        internal void SetGeneration(object target, long generation) => RequireTarget(target).Generation = generation;
        internal bool Contains(object target) => targets.TryGetValue(target, out _);
        internal void Remove(object target) => targets.Remove(target);

        public void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                requireAdmission();
                if (current is not null)
                {
                    throw new InvalidOperationException("A preview target registration is active.");
                }

                if (!PreviewNativeTargetContract.CachedConstructor.Available || !PreviewNativeTargetContract.CachedResize.Available)
                {
                    throw new NotSupportedException("Exact native target contract unavailable.");
                }

                Volatile.Write(ref current, this);
                Patch(PreviewNativeTargetContract.Constructor!, "Constructor");
                Patch(PreviewNativeTargetContract.Resize!, "Resize");
                var dispose = PreviewNativeTargetContract.Constructor!.DeclaringType!.GetMethod("Dispose",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, [typeof(bool)], null)!;
                Patch(dispose, "TargetDispose");
            }
        }

        public object? TryGetTarget(object player)
            => ReferenceEquals(Current, this) && playerType.IsInstanceOfType(player)
                && renderTarget.GetValue(player) is { } target && Contains(target)
                ? target : null;

        public PreviewTargetActualDescriptor ReadActual(object target, PreviewTargetRequest request)
            => PreviewTargetOwnerPatch.ReadActual(target, request, RequireTarget(target).Generation);

        public bool ReadFactoryCurrent(object target)
        {
            RequireTarget(target);
            return PreviewTargetOwnerPatch.ReadFactoryCurrentForDiagnostics(target);
        }

        public void RestoreStandard(object target)
        {
            RequireTarget(target);
            PreviewTargetOwnerPatch.RestoreStockTarget(target);
        }

        public void Resize(object target, int width, int height)
        {
            RequireTarget(target);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            try
            {
                PreviewNativeTargetContract.Resize!.Invoke(target, [width, height]);
            }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            }
        }

        private Target RequireTarget(object target)
        {
            if (!ReferenceEquals(Current, this) || !targets.TryGetValue(target, out var accepted) ||
                accepted.Thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("The native preview target is outside its registration or draw thread.");
            }

            return accepted;
        }

        private void Patch(MethodBase target, string name)
        {
            if (Harmony.GetPatchInfo(target) is { Owners.Count: > 0 })
            {
                throw new NotSupportedException("Foreign native target hook.");
            }

            foreach (var kind in name == "TargetDispose" ? new[] { "Prefix", "Finalizer" } : new[] { "Prefix", "Postfix", "Transpiler", "Finalizer" })
            {
                var method = typeof(PreviewTargetOwnerPatch).GetMethod(name + kind)!;
                patches.Add((target, method));
                var patch = new HarmonyMethod(method);
                harmony.Patch(target, prefix: kind == "Prefix" ? patch : null, postfix: kind == "Postfix" ? patch : null,
                    transpiler: kind == "Transpiler" ? patch : null, finalizer: kind == "Finalizer" ? patch : null);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                var errors = new List<Exception>();
                foreach (var (target, method) in patches.AsEnumerable().Reverse())
                {
                    try
                    {
                        harmony.Unpatch(target, method);
                    }
                    catch (Exception error) { errors.Add(error); }
                }
                foreach (var (target, method) in patches)
                {
                    var info = Harmony.GetPatchInfo(target);
                    if (info is not null && info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers)
                        .Concat(info.Finalizers).Any(p => p.PatchMethod == method))
                    {
                        errors.Add(new InvalidOperationException("Exact target hook remains installed."));
                    }
                }
                if (errors.Count != 0)
                {
                    throw new AggregateException("Native target hook closure failed.", errors);
                }

                patches.Clear();
                disposed = true;
                if (ReferenceEquals(current, this))
                {
                    Volatile.Write(ref current, null);
                }
            }
        }
    }
}

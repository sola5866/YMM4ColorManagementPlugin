using System.Reflection;
using HarmonyLib;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.HostLifecycle
{
    internal sealed class BundledInputStartupConnection(Action<IEnumerable<IPlugin>> prepare) : IDisposable
    {
        private readonly Action<IEnumerable<IPlugin>> connect = prepare;
        private readonly Harmony harmony = new("YMM4ColorManagementPlugin.Integration.BundledInputStartup");
        private static readonly object gate = new();
        private static BundledInputStartupConnection? current;
        private bool prepared;

        internal void Install()
        {
            const BindingFlags targetFlags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var updateOrder = typeof(PluginLoader).GetMethod("UpdatePluginOrder", targetFlags, Type.EmptyTypes);
            if (updateOrder?.ReturnType != typeof(void))
            {
                throw new NotSupportedException("The YMM4 input plugin ordering boundary is unavailable.");
            }

            lock (gate)
            {
                if (current is not null)
                {
                    throw new InvalidOperationException("Bundled input startup is already connected.");
                }

                current = this;
            }
            try
            {
                harmony.Patch(updateOrder, postfix: new HarmonyMethod(typeof(BundledInputStartupConnection), nameof(PreparePublishedInputs)));
                PreparePublishedInputs();
            }
            catch { Dispose(); throw; }
        }

        private static void PreparePublishedInputs()
        {
            var plugins = PluginLoader.Plugins;
            lock (gate)
            {
                if (current is not { prepared: false } owner || plugins is null)
                {
                    return;
                }
                // 一覧の公開前に再入した場合、次の並べ替え完了まで保留する。
                owner.connect(plugins);
                if (Environment.GetEnvironmentVariable("YMM4_FEATURE_STARTUP_TRACE") == "1")
                {
                    System.Diagnostics.Trace.WriteLine("feature-startup plugin-list-published input-endpoints-prepared");
                }

                owner.prepared = true;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (!ReferenceEquals(current, this))
                {
                    return;
                }

                harmony.UnpatchAll(harmony.Id);
                current = null;
            }
        }
    }
}

using System.Reflection;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileWriter
{
    internal sealed partial class NativeWriterConnection
    {
        // ここではネイティブとの対応だけを保持する。設定と定義は Projects の共通の所有者が管理する。
        private readonly Dictionary<Scenes, IDisposable> commandLineProjects = new(ReferenceEqualityComparer.Instance);
        internal static MethodInfo ResolveCommandLineTarget()
        {
            var cli = typeof(Project).Assembly.GetType("YukkuriMovieMaker.CommandLine.CommandLineEncoder", true)!;
            var prepare = cli.GetMethod("PrepareScenesAsync", BindingFlags.Static | BindingFlags.NonPublic, null, [typeof(Project)], null);
            if (prepare is null || prepare.ReturnType != typeof(Task<Scenes>))
            {
                throw new NotSupportedException("Native CLI Scene preparation unavailable.");
            }

            return prepare;
        }
        private void InstallCommandLine()
        {
            var target = ResolveCommandLineTarget();
            // CLI の Initialize は、EncodeAsync の中でこの中核を読み込む。
            // その後、実際の Project と確定したシーンが両方そろう最初の境界は Prepare。
            Patch(target, typeof(NativeWriterConnection).GetMethod(nameof(CommandLinePreparing), BindingFlags.Static | BindingFlags.NonPublic)!, "prefix");
            Patch(target, typeof(NativeWriterConnection).GetMethod(nameof(CommandLinePrepared), BindingFlags.Static | BindingFlags.NonPublic)!, "postfix");
            Patch(target, typeof(NativeWriterConnection).GetMethod(nameof(CommandLinePrepareFailed), BindingFlags.Static | BindingFlags.NonPublic)!, "finalizer");
        }
        private static void CommandLinePreparing(Project __0, out CommandLinePreparation __state)
        {
            long exact;
            lock (ownersGate)
            {
                exact = active?.binding ?? throw new InvalidOperationException("CLI Writer Host absent.");
            }

            __state = new(Enter(exact), __0);
        }
        private static void CommandLinePrepared(CommandLinePreparation __state, ref Task<Scenes> __result) => __result = __state.Observe(__result);
        private static Exception? CommandLinePrepareFailed(CommandLinePreparation? __state, Exception? __exception)
        {
            if (__exception is not null)
            {
                __state?.End();
            }

            return __exception;
        }
        private sealed class CommandLinePreparation(NativeWriterConnection owner, Project project)
        {
            private int ended;
            internal void End()
            {
                if (Interlocked.Exchange(ref ended, 1) == 0)
                {
                    owner.Exit();
                }
            }
            internal async Task<Scenes> Observe(Task<Scenes> task)
            {
                try
                {
                    var prepared = await task.ConfigureAwait(false);
                    lock (owner.gate)
                    {
                        ObjectDisposedException.ThrowIf(owner.closing, owner);
                        if (owner.commandLineProjects.ContainsKey(prepared))
                        {
                            throw new InvalidOperationException("CLI Scenes already prepared.");
                        }

                        var scope = owner.host.Projects.OpenExportProject(project, prepared);
                        try
                        {
                            owner.commandLineProjects.Add(prepared, scope);
                        }
                        catch { scope.Dispose(); throw; }
                    }
                    return prepared;
                }
                finally { End(); }
            }
        }
        private IDisposable? TakeCommandLineProject(Scenes prepared)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                return commandLineProjects.Remove(prepared, out var scope) ? scope : null;
            }
        }
        private void CloseCommandLineProjects()
        {
            IDisposable[] pending;
            lock (gate)
            {
                pending = commandLineProjects.Values.ToArray();
                commandLineProjects.Clear();
            }
            foreach (var scope in pending)
            {
                try
                {
                    scope.Dispose();
                }
                catch (Exception error)
                {
                    lock (gate)
                    {
                        failures.Add(error);
                    }
                }
            }
        }
    }
}

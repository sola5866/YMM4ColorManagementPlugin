using System.Reflection;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.Features
{
    // 同梱先へソースとして取り込みます。標準入口をロードする際に中核や SDK を必要としません。
    internal sealed class OptionalColorManagementFeature<TEndpoint>(string featureId, int version, string transport)
        where TEndpoint : class
    {
        private const string HostName = "YMM4ColorManagementPlugin.Integration.ColorManagementPlugin";
        private readonly object gate = new();
        private Result? resolved;

        internal sealed record Result(string Status, TEndpoint? Endpoint, string? Reason);

        private static readonly Result Pending = new("pending", null, "startup-feature-pending");

        internal Result Current => Volatile.Read(ref resolved) ?? Pending;

        // YMM4 が全プラグインの生成と一覧公開を終えた後、SetCulture から呼びます。
        internal void Prepare()
        {
            if (Volatile.Read(ref resolved) is not null || PluginLoader.Plugins is not { } plugins)
            {
                return;
            }

            lock (gate)
            {
                if (resolved is not null)
                {
                    return;
                }

                var (result, retry) = FindEndpoint(plugins);
                Publish(result);
                if (retry is { } deferred)
                {
                    _ = PublishAfterCleanup(deferred);
                }
            }
        }

        private Task? cleanupPending;

        private async Task PublishAfterCleanup((Task Cleanup, Func<Result> Read) retry)
        {
            if (ReferenceEquals(cleanupPending, retry.Cleanup))
            {
                return;
            }

            cleanupPending = retry.Cleanup;
            try
            {
                await retry.Cleanup.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 起動失敗の後始末が立証できなかった場合は、ホストが拒否理由を返します。
            }
            lock (gate)
            {
                if (resolved is null)
                {
                    Publish(retry.Read());
                }
            }
        }

        private void Publish(Result result)
        {
            if (result.Status == "pending" || result.Reason == "host-admission-closed")
            {
                return;
            }

            Volatile.Write(ref resolved, result);
            if (Environment.GetEnvironmentVariable("YMM4_FEATURE_STARTUP_TRACE") == "1")
            {
                System.Diagnostics.Trace.WriteLine($"feature-startup {featureId}/{version}/{transport} {result.Status} {result.Reason}");
            }
        }

        private (Result Result, (Task Cleanup, Func<Result> Read)? Retry) FindEndpoint(IEnumerable<IPlugin> plugins)
        {
            var hosts = plugins.Where(plugin => plugin.GetType().FullName == HostName).Take(2).ToArray();
            if (hosts.Length == 0)
            {
                return (new("unavailable", null, "host-not-installed"), null);
            }

            if (hosts is not [var host] || host.GetType().Assembly.GetName().Name != "YMM4ColorManagementPlugin.Integration")
            {
                return (new("blocked", null, "host-identity-ambiguous"), null);
            }

            var method = host.GetType().GetMethod("ResolveBundledColorConnection", BindingFlags.NonPublic | BindingFlags.Instance,
                [typeof(string), typeof(int), typeof(string)]);
            if (method?.ReturnType != typeof(ValueTuple<string, int, string, object, string>))
            {
                return (new("unsupported", null, "incompatible-feature-resolver"), null);
            }

            var query = method.CreateDelegate<Func<string, int, string, (string Status, int Version, string? Transport, object? Endpoint, string? Reason)>>(host);
            var answer = query(featureId, version, transport);
            return (Check(answer), answer is { Status: "pending", Endpoint: Task cleanup }
                ? (cleanup, () => Check(query(featureId, version, transport))) : null);
        }

        private Result Check((string Status, int Version, string? Transport, object? Endpoint, string? Reason) answer)
        {
            if (answer.Status is "pending" or "blocked" or "unavailable" or "unsupported")
            {
                return new(answer.Status, null, answer.Reason);
            }

            if (answer.Status == "ready" && answer.Version == version && answer.Transport == transport && answer.Endpoint is TEndpoint endpoint)
            {
                return new("ready", endpoint, null);
            }

            return new("unsupported", null, "incompatible-feature-endpoint");
        }
    }
}

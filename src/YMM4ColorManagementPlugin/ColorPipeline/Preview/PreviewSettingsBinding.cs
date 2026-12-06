using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Preview
{
    // ここでは有効化の識別情報だけを保持する。設定は参加側が所有する。
    internal sealed class PreviewSettingsBinding
    {
        private sealed record Binding(long Host, long Owner, IPreviewSettingsService Service);
        private readonly object gate = new();
        private Binding? current;
        private long latestHost, latestOwner;
        private static readonly PreviewToneMappingSnapshot unavailable = new(new("off", 100), 0);
        internal bool Bind(long host, long owner, IPreviewSettingsService service)
        {
            ArgumentNullException.ThrowIfNull(service);
            if (host <= 0 || owner <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(owner));
            }

            lock (gate)
            {
                if (current is { } value && value.Host == host && value.Owner == owner)
                {
                    return ReferenceEquals(value.Service, service);
                }

                if (host < latestHost || host == latestHost && owner <= latestOwner)
                {
                    return false;
                }

                latestHost = host;
                latestOwner = owner;
                Volatile.Write(ref current, new(host, owner, service));
                return true;
            }
        }
        internal bool Unbind(long host, long owner, IPreviewSettingsService service)
        {
            lock (gate)
            {
                if (current is not { } value || value.Host != host || value.Owner != owner || !ReferenceEquals(value.Service, service))
                {
                    return false;
                }

                Volatile.Write(ref current, null);
                return true;
            }
        }
        internal PreviewToneMappingSnapshot GetToneMapping() => Volatile.Read(ref current)?.Service.GetToneMapping() ?? unavailable;
    }
}

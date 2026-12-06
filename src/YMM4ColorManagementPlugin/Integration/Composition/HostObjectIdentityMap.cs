using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Composition
{
    /// <summary>ネイティブのインスタンス同士を区別します。プロジェクトの設定とフレーム状態はパイプライン側に残します。
    /// 値やパスの一致を根拠に、別のネイティブオブジェクトを同一視しません。</summary>
    internal sealed class HostObjectIdentityMap
    {
        private sealed record Identity(HostObjectId Value);
        private readonly ConditionalWeakTable<object, Identity> identities = new();
        private readonly object gate = new();
        private readonly long generation;
        private long next;
        internal HostObjectIdentityMap(long generation)
        {
            if (generation <= 0)
            {
                throw new InvalidOperationException("Host generation is invalid.");
            }

            this.generation = generation;
        }
        internal bool TryGetNative<T>(HostObjectId id, out T? native) where T : class
        {
            lock (gate)
            {
                native = null;
                if (!id.IsValid || id.HostGeneration != generation)
                {
                    return false;
                }

                foreach (var pair in identities)
                {
                    if (pair.Value.Value == id && pair.Key is T exact)
                    {
                        native = exact;
                        return true;
                    }
                }

                return false;
            }
        }
        internal HostObjectId Get(object native)
        {
            ArgumentNullException.ThrowIfNull(native);
            lock (gate)
            {
                if (identities.TryGetValue(native, out var known))
                {
                    return known.Value;
                }

                var value = new HostObjectId(generation, checked(++next));
                identities.Add(native, new(value));
                return value;
            }
        }
    }
}

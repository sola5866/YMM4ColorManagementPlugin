using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Registration;
namespace YMM4ColorManagementPlugin.PluginApi.Bindings
{
    /// <summary>同じ接続を参照カウントで保持します。最後の返却時に、共有ロックの外で接続を解放します。</summary>
    internal class ProviderBindingLease : IProviderBindingLease
    {
        internal sealed class Shared(ParticipantRegistry registry, IParticipant participant, IColorManagementHost host, BindingStamp stamp,
            ExecutionDomain domain, ITransformProvider? transform, TransformProviderDescriptor? descriptor,
            Func<bool> current, Action release)
        {
            internal readonly object Gate = new();
            internal readonly ParticipantRegistry Registry = registry;
            internal readonly IParticipant Participant = participant;
            internal readonly IColorManagementHost Host = host;
            internal readonly BindingStamp Stamp = stamp;
            internal readonly ExecutionDomain Domain = domain;
            internal readonly ITransformProvider? Transform = transform;
            internal readonly TransformProviderDescriptor? Descriptor = descriptor;
            internal readonly Func<bool> Current = current;
            internal readonly Action Release = release;
            internal int References = 1;
        }
        protected readonly Shared shared;
        protected bool disposed;
        internal ProviderBindingLease(Shared shared) => this.shared = shared;
        protected void Check()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
        }
        internal ParticipantRegistry RegistryOwner => shared.Registry;
        internal static ProviderBindingLease Create(Shared shared) => shared.Transform is null
            ? new ProviderBindingLease(shared) : new TransformProviderBindingLease(shared);
        public IParticipant Provider
        {
            get
            {
                lock (shared.Gate)
                {
                    Check();
                    return shared.Participant;
                }
            }
        }
        public IColorManagementHost Host
        {
            get
            {
                lock (shared.Gate)
                {
                    Check();
                    return shared.Host;
                }
            }
        }
        public BindingStamp Stamp
        {
            get
            {
                lock (shared.Gate)
                {
                    Check();
                    return shared.Stamp;
                }
            }
        }
        public ExecutionDomain Domain
        {
            get
            {
                lock (shared.Gate)
                {
                    Check();
                    return shared.Domain;
                }
            }
        }
        public bool IsCurrent
        {
            get
            {
                lock (shared.Gate)
                {
                    return !disposed && shared.Current();
                }
            }
        }
        public IProviderBindingLease Retain()
        {
            lock (shared.Gate)
            {
                Check();
                shared.References = checked(shared.References + 1);
                return Create(shared);
            }
        }
        public void Dispose()
        {
            bool release;
            lock (shared.Gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                release = --shared.References == 0;
            }
            if (release)
            {
                shared.Release();
            }
        }
    }

    internal sealed class TransformProviderBindingLease(ProviderBindingLease.Shared shared) : ProviderBindingLease(shared), ITransformProviderBindingLease
    {
        public ITransformProvider TransformProvider
        {
            get
            {
                lock (shared.Gate)
                {
                    Check();
                    return shared.Transform!;
                }
            }
        }
        public TransformProviderDescriptor TransformDescriptor
        {
            get
            {
                lock (shared.Gate)
                {
                    Check();
                    return shared.Descriptor!;
                }
            }
        }
        public new ITransformProviderBindingLease Retain() => (ITransformProviderBindingLease)base.Retain();
    }
}

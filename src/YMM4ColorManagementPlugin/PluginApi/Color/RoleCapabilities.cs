using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Collections.Frozen;

namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    internal enum PluginRole
    {
        Writer = 1, VideoInput, Preview, Transform, Effect, ImageSource
    }

    internal sealed record ParticipantIdentity
    {
        public ParticipantIdentity(string id, PluginRole role)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException("participant-id-required", nameof(id));
            }

            if (!Enum.IsDefined(role))
            {
                throw new ArgumentOutOfRangeException(nameof(role));
            }

            Id = id;
            Role = role;
        }
        public string Id
        {
            get;
        }
        public PluginRole Role
        {
            get;
        }
    }

    internal sealed class ParticipantDescriptor
    {
        public ParticipantDescriptor(ParticipantIdentity identity,
            string canonicalContractId, string implementationVersion)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (string.IsNullOrWhiteSpace(canonicalContractId) || string.IsNullOrWhiteSpace(implementationVersion))
            {
                throw new ArgumentException("participant-contract-and-version-required");
            }

            Identity = identity;
            CanonicalContractId = canonicalContractId;
            ImplementationVersion = implementationVersion;
        }
        public ParticipantIdentity Identity
        {
            get;
        }
        public string CanonicalContractId
        {
            get;
        }
        public string ImplementationVersion
        {
            get;
        }
    }

    /// <summary>ホストの識別子と共有画素の契約 ID、および受け入れる役割を確定します。</summary>
    internal sealed class HostDescriptor
    {
        public HostDescriptor(string id, string canonicalContractId,
            IEnumerable<PluginRole> roles)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(canonicalContractId))
            {
                throw new ArgumentException("host-id-and-contract-required");
            }

            ArgumentNullException.ThrowIfNull(roles);
            var copy = roles.ToFrozenSet();
            if (copy.Any(role => !Enum.IsDefined(role)))
            {
                throw new ArgumentException("host-role-invalid", nameof(roles));
            }

            Id = id;
            CanonicalContractId = canonicalContractId;
            Roles = copy;
        }
        public string Id
        {
            get;
        }
        public string CanonicalContractId
        {
            get;
        }
        public IReadOnlySet<PluginRole> Roles
        {
            get;
        }
    }

    internal interface IParticipant
    {
        ParticipantDescriptor Descriptor
        {
            get;
        }
    }
}

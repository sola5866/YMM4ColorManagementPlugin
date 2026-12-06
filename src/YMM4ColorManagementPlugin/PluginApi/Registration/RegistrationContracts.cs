using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Registration
{
    internal interface IRegistration : IDisposable
    {
        ParticipantIdentity Identity
        {
            get;
        }
        long Generation
        {
            get;
        }
        bool IsCurrent
        {
            get;
        }
    }
    internal sealed class RegisteredParticipant
    {
        internal RegisteredParticipant(IParticipant participant, ParticipantDescriptor descriptor, long generation, RgbFrameCapabilities? rgbCapabilities = null)
        {
            Participant = participant;
            Descriptor = descriptor;
            Generation = generation;
            RgbCapabilities = rgbCapabilities;
        }
        public RgbFrameCapabilities? RgbCapabilities
        {
            get;
        }
        public IParticipant Participant
        {
            get;
        }
        public ParticipantDescriptor Descriptor
        {
            get;
        }
        public long Generation
        {
            get;
        }
    }
    /// <summary>参加者の一覧とホストの登録状態を同じ時点で取得した変更不可のスナップショットです。</summary>
    internal sealed class ParticipantSnapshot
    {
        internal ParticipantSnapshot(ParticipantRegistry owner, IReadOnlyList<RegisteredParticipant> participants,
            long generation, IColorManagementHost? host, HostDescriptor? hostDescriptor, long hostGeneration)
        {
            Owner = owner;
            Participants = Array.AsReadOnly(participants.ToArray());
            Generation = generation;
            Host = host;
            HostDescriptor = hostDescriptor;
            HostGeneration = hostGeneration;
        }
        internal ParticipantRegistry Owner
        {
            get;
        }
        public IReadOnlyList<RegisteredParticipant> Participants
        {
            get;
        }
        public long Generation
        {
            get;
        }
        public IColorManagementHost? Host
        {
            get;
        }
        public HostDescriptor? HostDescriptor
        {
            get;
        }
        public long HostGeneration
        {
            get;
        }
    }
}

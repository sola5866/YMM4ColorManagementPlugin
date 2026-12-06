namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>供給側と機能の版、およびホスト・スナップショット・参加者・バックエンドの各世代を照合する識別情報です。</summary>
    internal readonly record struct BindingStamp
    {
        public BindingStamp(long hostGeneration, long snapshotGeneration, long participantGeneration,
            long backendGeneration, string providerId, int capabilityRevision)
        {
            if (hostGeneration <= 0 || snapshotGeneration <= 0 || participantGeneration <= 0 ||
                backendGeneration <= 0 || capabilityRevision <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(hostGeneration));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
            HostGeneration = hostGeneration;
            SnapshotGeneration = snapshotGeneration;
            ParticipantGeneration = participantGeneration;
            BackendGeneration = backendGeneration;
            ProviderId = providerId;
            CapabilityRevision = capabilityRevision;
        }
        public long HostGeneration
        {
            get;
        }
        public long SnapshotGeneration
        {
            get;
        }
        public long ParticipantGeneration
        {
            get;
        }
        public long BackendGeneration
        {
            get;
        }
        public string ProviderId
        {
            get;
        }
        public int CapabilityRevision
        {
            get;
        }
        public bool IsValid => HostGeneration > 0;
    }
}

namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    internal enum ExecutionDomain
    {
        Preview = 1, Export = 2, Input = 3, EffectPreview = 4, EffectExport = 5
    }

    /// <summary>対応するルートとソースの更新、および要求位置を識別します。既定値は無効です。</summary>
    internal readonly record struct FrameStamp
    {
        public FrameStamp(HostObjectId root, HostObjectId source, ExecutionDomain domain,
            long generation, long updateSequence, TimeSpan position)
        {
            if (!root.IsValid || !source.IsValid || root.HostGeneration != source.HostGeneration)
            {
                throw new ArgumentException("Root and source must belong to the same host generation.");
            }

            if (!Enum.IsDefined(domain) || generation <= 0 || updateSequence < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(generation));
            }

            Root = root;
            Source = source;
            Domain = domain;
            Generation = generation;
            UpdateSequence = updateSequence;
            Position = position;
        }
        public HostObjectId Root
        {
            get;
        }
        public HostObjectId Source
        {
            get;
        }
        public ExecutionDomain Domain
        {
            get;
        }
        public long Generation
        {
            get;
        }
        public long UpdateSequence
        {
            get;
        }
        public TimeSpan Position
        {
            get;
        }
        public bool IsValid => Generation > 0;
    }
}

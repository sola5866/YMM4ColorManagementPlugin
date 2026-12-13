using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    /// <summary>同期 Update の間に借用する権限です。値を保持しても受付期間は延長されません。</summary>
    internal sealed class VideoFileSourceUpdateContext : IFrameUpdateReadAuthority
    {
        private readonly Func<bool> current;
        private readonly Func<ColorFrameInfo, VideoSourceColorInfo, bool> validateColor;
        internal VideoFileSourceUpdateContext(FrameStamp frame, ExecutionContextStamp context, BindingStamp binding,
            VideoInputResolutionSnapshot resolution, Func<bool> current, IFrameUseFactory frameUses,
            Func<ColorFrameInfo, VideoSourceColorInfo, bool> validateColor, bool allowConsumerOrderedGpuInput = false)
        {
            if (!frame.IsValid || frame.Domain != ExecutionDomain.Input || !context.IsValid || !binding.IsValid
                || frame.Source.HostGeneration != binding.HostGeneration)
            {
                throw new ArgumentException("Invalid source Update identity.");
            }

            Frame = frame;
            Context = context;
            Binding = binding;
            Resolution = resolution ?? throw new ArgumentNullException(nameof(resolution));
            this.current = current ?? throw new ArgumentNullException(nameof(current));
            FrameUses = frameUses ?? throw new ArgumentNullException(nameof(frameUses));
            this.validateColor = validateColor ?? throw new ArgumentNullException(nameof(validateColor));
            AllowConsumerOrderedGpuInput = allowConsumerOrderedGpuInput;
        }
        public FrameStamp Frame
        {
            get;
        }
        public ExecutionContextStamp Context
        {
            get;
        }
        public BindingStamp Binding
        {
            get;
        }
        public VideoInputResolutionSnapshot Resolution
        {
            get;
        }
        public bool IsCurrent => current();
        public void RequireCurrent()
        {
            if (!IsCurrent)
            {
                throw new VideoInputResolutionSnapshotStaleException();
            }
        }
        internal IFrameUseFactory FrameUses
        {
            get;
        }
        internal bool AllowConsumerOrderedGpuInput { get; }
        internal bool ValidateColor(ColorFrameInfo info, VideoSourceColorInfo sourceColor) => validateColor(info, sourceColor);
    }
}

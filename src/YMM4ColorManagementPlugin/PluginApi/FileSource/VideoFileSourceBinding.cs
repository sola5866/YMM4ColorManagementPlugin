using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    /// <summary>ホストが所有する接続権限です。対応する動画ソースだけが借用します。</summary>
    internal sealed class VideoFileSourceBinding
    {
        private readonly Func<bool> current;
        private readonly Func<VideoInputResolutionSnapshot> capture;
        internal VideoFileSourceBinding(BindingStamp stamp, HostObjectId source, string session,
            Func<bool> current, Func<VideoInputResolutionSnapshot> capture)
        {
            if (!stamp.IsValid || !source.IsValid || source.HostGeneration != stamp.HostGeneration)
            {
                throw new ArgumentException("Invalid video source binding.");
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(session);
            Stamp = stamp;
            SourceToken = source;
            SourceSessionKey = session;
            this.current = current ?? throw new ArgumentNullException(nameof(current));
            this.capture = capture ?? throw new ArgumentNullException(nameof(capture));
        }
        public BindingStamp Stamp
        {
            get;
        }
        public HostObjectId SourceToken
        {
            get;
        }
        public string SourceSessionKey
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
        public VideoInputResolutionSnapshot CaptureResolutionSnapshot()
        {
            RequireCurrent();
            var snapshot = capture();
            if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.SnapshotId)
                || snapshot.Request?.SourceSessionToken != SourceSessionKey)
            {
                throw new VideoInputResolutionSnapshotStaleException();
            }

            RequireCurrent();
            return snapshot;
        }
    }
}

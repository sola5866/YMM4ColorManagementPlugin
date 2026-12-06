using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    /// <summary>借用する生成スコープです。ホストが受付と停止を担当し、後片付けが済むまで必要な参照を保持します。</summary>
    internal sealed class VideoFileSourceCreationContext
    {
        private readonly Action<Task> trackCleanup;
        private readonly Func<long, string, ICpuResourceMemoryAllocation> reserveCpu;

        internal VideoFileSourceCreationContext(CancellationToken cancellationToken, Action<Task> trackCleanup,
            IResourceMemoryHost resourceMemory, VideoInputPolicy policy, Func<long, string, ICpuResourceMemoryAllocation>? reserveCpu = null)
        {
            ArgumentNullException.ThrowIfNull(trackCleanup);
            ResourceMemory = resourceMemory ?? throw new ArgumentNullException(nameof(resourceMemory));
            Policy = policy ?? throw new ArgumentNullException(nameof(policy));
            CancellationToken = cancellationToken;
            this.trackCleanup = trackCleanup;
            this.reserveCpu = reserveCpu ?? ((bytes, purpose) => (ResourceMemory.CpuMemory
                ?? throw new NotSupportedException("Video source CPU memory budget unavailable.")).Reserve(bytes, purpose));
        }

        public CancellationToken CancellationToken
        {
            get;
        }
        internal IResourceMemoryHost ResourceMemory
        {
            get;
        }
        internal VideoInputPolicy Policy
        {
            get;
        }

        /// <summary>生成中に、ソースが所有する CPU 領域をホストの予算に予約します。
        /// 確保後に Commit を呼び、領域を返却した後で予約を Dispose します。</summary>
        public VideoSourceMemoryReservation ReserveCpuMemory(long bytes, string purpose)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
            ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
            CancellationToken.ThrowIfCancellationRequested();
            return new VideoSourceMemoryReservation(reserveCpu(bytes, purpose));
        }

        /// <summary>完了していない処理も含め、戻るか例外を送出する前に後片付けの担当を引き渡します。</summary>
        public void TrackCleanup(Task completion)
        {
            ArgumentNullException.ThrowIfNull(completion);
            trackCleanup(completion);
        }
    }

    /// <summary>動画入力側が所有する CPU 領域の予算です。確保と返却は入力側が担当します。</summary>
    internal sealed class VideoSourceMemoryReservation : IDisposable
    {
        private readonly object gate = new();
        private ICpuResourceMemoryAllocation? reservation;

        internal VideoSourceMemoryReservation(ICpuResourceMemoryAllocation reservation) => this.reservation = reservation;

        public void Commit()
        {
            lock (gate)
            {
                (reservation ?? throw new ObjectDisposedException(nameof(VideoSourceMemoryReservation))).Commit();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                reservation?.Dispose();
                reservation = null;
            }
        }
    }
}

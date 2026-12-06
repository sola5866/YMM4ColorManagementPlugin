using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Registration;
namespace YMM4ColorManagementPlugin.PluginApi.Bindings.ImageAcquisition
{
    // CPU ストレージの寿命はネイティブの取得結果に合わせる。参加側の登録や
    // 要求・フレームの権限は保持せず、実行ごとに新しい紐付けを取得する。
    internal sealed class OriginalImageAcquisition : IDisposable
    {
        private readonly object gate = new();
        private IOriginalImageLease? image;
        private readonly ParticipantIdentity identity;
        private readonly BindingStamp origin;
        private int references = 1;
        private bool returned;
        internal OriginalImageAcquisition(IOriginalImageLease image, ParticipantIdentity identity, BindingStamp origin)
        {
            this.image = image;
            this.identity = identity;
            this.origin = origin;
        }
        internal OriginalImageReadScope Bind(ParticipantRegistry registry, ParticipantSnapshot snapshot, ImageSourceAttachRequest request)
        {
            request.Cancellation.ThrowIfCancellationRequested();
            if (!request.SourceToken.IsValid || request.SourceToken.HostGeneration != snapshot.HostGeneration || request.RequestGeneration < 1
                || string.IsNullOrWhiteSpace(request.FilePath))
            {
                throw new ArgumentException("original-image-acquisition-request-invalid");
            }

            IProviderBindingLease? binding = null;
            IOriginalImageLease? borrow = null;
            try
            {
                binding = BindCompleted(registry, snapshot);
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(returned || image is null, this);
                    var next = checked(references + 1);
                    borrow = image is ITrustedOriginalImageLease ? new TrustedBorrow(this) : new Borrow(this);
                    references = next;
                }
                var result = new OriginalImageReadScope(borrow, binding, request.Cancellation, registry);
                borrow = null;
                binding = null;
                return result;
            }
            finally { try { borrow?.Dispose(); } finally { binding?.Dispose(); } }
        }
        // GPU の処理が済んだストレージには、現行の登録を保持する参照だけが必要になる。
        // CPU サンプルはネイティブの取得結果が保持し、変換時にだけ借用する。
        internal IProviderBindingLease BindCompleted(ParticipantRegistry registry, ParticipantSnapshot snapshot)
        {
            if (!registry.TryAcquireBinding(snapshot, identity, ExecutionDomain.Input, out var binding) || binding is null)
            {
                throw new InvalidOperationException("original-image-acquisition-provider-unavailable");
            }

            try
            {
                var stamp = binding.Stamp;
                if (!binding.IsCurrent || stamp.HostGeneration != origin.HostGeneration || stamp.ParticipantGeneration != origin.ParticipantGeneration
                    || stamp.BackendGeneration != origin.BackendGeneration || stamp.ProviderId != origin.ProviderId || stamp.CapabilityRevision != origin.CapabilityRevision)
                {
                    throw new InvalidOperationException("original-image-acquisition-provider-changed");
                }

                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(returned || image is null, this);
                }

                return binding;
            }
            catch { binding.Dispose(); throw; }
        }
        private IOriginalImageLease Current
        {
            get
            {
                lock (gate)
                {
                    return image ?? throw new ObjectDisposedException(nameof(OriginalImageAcquisition));
                }
            }
        }
        private void Release()
        {
            IOriginalImageLease? last = null;
            lock (gate)
            {
                if (--references == 0)
                {
                    last = image;
                    image = null;
                }
            }
            last?.Dispose();
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (returned)
                {
                    return;
                }

                returned = true;
            }
            Release();
        }
        private class Borrow(OriginalImageAcquisition owner) : IOriginalImageLease
        {
            private OriginalImageAcquisition? held = owner;
            protected IOriginalImageLease Current => (Volatile.Read(ref held) ?? throw new ObjectDisposedException(nameof(Borrow))).Current;
            public OriginalImageDescription Description => Current.Description;
            public ReadOnlyMemory<ushort> Samples => Current.Samples;
            public ReadOnlyMemory<ushort> SeparateAlpha => Current.SeparateAlpha;
            public void Dispose() => Interlocked.Exchange(ref held, null)?.Release();
        }
        private sealed class TrustedBorrow(OriginalImageAcquisition owner) : Borrow(owner), ITrustedOriginalImageLease
        {
            public Func<string, (string Route, object? Execute, string? Reason)>? SelectRenderRoute
                => ((ITrustedOriginalImageLease)Current).SelectRenderRoute;
        }
    }
}

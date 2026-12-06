using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Registration;
namespace YMM4ColorManagementPlugin.PluginApi.Bindings.ImageAcquisition
{
    // ホストが返却するまで、CPU のリースと登録を保持する参照の両方を所有する。
    // 実行・採用の前には登録が現行か再確認する。デコードの成功だけでは現行性は分からない。
    // 登録が解除されても、借用中の読取り側はストレージを使い続けられる。
    internal sealed class OriginalImageReadScope : IDisposable
    {
        private IOriginalImageLease? image;
        private IProviderBindingLease? binding;
        private readonly CancellationToken cancellation;
        private readonly ParticipantRegistry registry;
        private int committed;
        internal OriginalImageReadScope(IOriginalImageLease image, IProviderBindingLease binding, CancellationToken cancellation, ParticipantRegistry registry)
        {
            this.image = image;
            this.binding = binding;
            this.cancellation = cancellation;
            this.registry = registry;
        }
        private IOriginalImageLease Image => Volatile.Read(ref image) ?? throw new ObjectDisposedException(nameof(OriginalImageReadScope));
        internal BindingStamp Binding => Volatile.Read(ref binding)?.Stamp ?? throw new ObjectDisposedException(nameof(OriginalImageReadScope));
        public OriginalImageDescription Description => Image.Description;
        public ReadOnlyMemory<ushort> Samples => Image.Samples;
        public ReadOnlyMemory<ushort> SeparateAlpha => Image.SeparateAlpha;
        internal IOriginalImageLease Storage => Image;
        internal OriginalImageAcquisition DetachAcquisition()
        {
            RequireCurrent();
            var provider = Volatile.Read(ref binding)!;
            var storage = Interlocked.Exchange(ref image, null) ?? throw new ObjectDisposedException(nameof(OriginalImageReadScope));
            try
            {
                return new(storage, provider.Provider.Descriptor.Identity, provider.Stamp);
            }
            catch { storage.Dispose(); throw; }
        }
        public void RequireCurrent()
        {
            cancellation.ThrowIfCancellationRequested();
            if (Volatile.Read(ref binding)?.IsCurrent != true)
            {
                throw new InvalidOperationException("original-image-binding-stale");
            }

            _ = Image;
        }
        internal bool TryCommit()
        {
            var held = Volatile.Read(ref binding);
            return held is not null && registry.RunCurrentTransfer(held, cancellation, () => Interlocked.CompareExchange(ref committed, 1, 0) == 0);
        }
        public void Dispose()
        {
            var value = Interlocked.Exchange(ref image, null);
            var held = Interlocked.Exchange(ref binding, null);
            try
            {
                value?.Dispose();
            }
            finally { held?.Dispose(); }
        }
    }
}

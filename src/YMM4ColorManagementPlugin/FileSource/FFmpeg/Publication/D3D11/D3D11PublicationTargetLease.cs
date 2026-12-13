using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    /// <summary>
    /// 公開用スロットを借り、公開候補への引き渡しまたはプールへの返却を管理する。
    /// </summary>
    internal sealed class D3D11PublicationTargetLease : IDisposable
    {
        private D3D11SameDeviceTexturePool? owner;
        private readonly D3D11SameDeviceTexturePool.Slot slot;

        internal D3D11PublicationTargetLease(
            D3D11SameDeviceTexturePool owner,
            D3D11SameDeviceTexturePool.Slot slot)
        {
            this.owner = owner;
            this.slot = slot;
        }

        internal ID3D11Texture2D Texture => slot.Texture;
        internal D3D11ColorEncodingDispatch.ValidatedOutput GetShaderOutput(ID3D11Device device) => slot.GetShaderOutput(device);
        internal D3D11CrossDeviceCanonicalBridge.SharedPublicationSurface? Shared => slot.Shared;
        internal bool IsOwnedBy(D3D11SameDeviceTexturePool pool) => ReferenceEquals(owner, pool);

        /// <summary>変換した面を公開候補に引き渡す。隔離されたスロットは返却しても再利用されない。</summary>
        internal SourceRgbPublicationCandidate Complete(
            string providerId,
            string selectionReason,
            D3D11PendingCanonicalCompletion? pendingProducer = null, Action<Task>? trackOrderedCleanup = null,
            bool integerConstructionValidated = false)
        {
            var current = owner ?? throw new InvalidOperationException("The G2 target lease is closed.");
            var candidate = current.Complete(slot, providerId, selectionReason, pendingProducer, trackOrderedCleanup,
                integerConstructionValidated);
            // 公開候補へ引き渡した後は、このリースからスロットを返却しない。
            owner = null;
            return candidate;
        }

        internal void Quarantine()
        {
            var current = Interlocked.Exchange(ref owner, null);
            current?.Quarantine(slot);
        }

        internal Action? QuarantinePendingCompletion()
        {
            var current = Interlocked.Exchange(ref owner, null);
            return current?.QuarantinePendingCompletion(slot);
        }

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref owner, null);
            current?.Abandon(slot);
        }
    }
}

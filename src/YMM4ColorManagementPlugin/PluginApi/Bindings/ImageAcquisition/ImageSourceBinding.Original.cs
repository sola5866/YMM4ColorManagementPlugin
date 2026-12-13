using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Registration;
namespace YMM4ColorManagementPlugin.PluginApi.Bindings.ImageAcquisition
{
    internal static class ImageSourceBinding
    {
        public const string OriginalFailurePrefix = "original-image-source-failed:";
        internal const string StandardWicRequiredPrefix = "original-image-requires-standard-wic:";
        // この入口を呼ぶと、プロバイダーと対応機能を調べる前に、この原画取得経路が選択される。
        // 初回の読取りを含め、いずれの拒否でも当該要求はここで終了する。
        internal static bool TryAcquireOriginal(ParticipantRegistry registry, ParticipantSnapshot snapshot,
            ImageSourceAttachRequest request, out OriginalImageReadScope? result, out string reason)
        {
            ArgumentNullException.ThrowIfNull(registry);
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(request);
            result = null;
            reason = OriginalFailurePrefix + "unavailable";
            if (!request.SourceToken.IsValid || request.SourceToken.HostGeneration != snapshot.HostGeneration || request.RequestGeneration < 1
                || string.IsNullOrWhiteSpace(request.FilePath))
            {
                return false;
            }

            if (request.Cancellation.IsCancellationRequested)
            {
                reason = "image-source-cancelled";
                return false;
            }
            return TryAcquireOriginalCpu(registry, snapshot, new(request.FilePath, request.Cancellation)
            {
                CpuMemory = request.CpuMemory
            }, out result, out reason);
        }
        internal static bool TryAcquireOriginalCpu(ParticipantRegistry registry, ParticipantSnapshot snapshot,
            OriginalImageReadRequest request, out OriginalImageReadScope? result, out string reason,
            ParticipantIdentity? selected = null)
        {
            result = null;
            reason = OriginalFailurePrefix + "unavailable";
            foreach (var registered in snapshot.Participants.Where(p => p.Descriptor.Identity.Role == PluginRole.ImageSource &&
                (selected is null || p.Descriptor.Identity == selected)))
            {
                IProviderBindingLease? held = null;
                IOriginalImageLease? image = null;
                try
                {
                    if (!registry.TryAcquireBinding(snapshot, registered.Descriptor.Identity, ExecutionDomain.Input, out held))
                    {
                        return false;
                    }

                    if (held!.Provider is not IOriginalImageSourceParticipant provider || provider.OriginalImageCapabilityRevision != 1)
                    {
                        reason = OriginalFailurePrefix + "capability";
                        return false;
                    }
                    if (!Current())
                    {
                        if (request.Cancellation.IsCancellationRequested)
                        {
                            reason = "image-source-cancelled";
                        }

                        return false;
                    }
                    if (!provider.TryAcquireOriginalImage(request, out image, out var detail) || image is null)
                    {
                        reason = request.Cancellation.IsCancellationRequested ? "image-source-cancelled" : OriginalFailurePrefix + detail;
                        return false;
                    }
                    var description = image.Description;
                    var samples = image.Samples;
                    var alpha = image.SeparateAlpha;
                    ValidateOriginal(description, samples, alpha);
                    if (!Current())
                    {
                        if (request.Cancellation.IsCancellationRequested)
                        {
                            reason = "image-source-cancelled";
                        }

                        return false;
                    }
                    if (!TryAcceptOwnership(image, request))
                    {
                        var copied = SnapshotOriginal(description, samples, alpha, request.CpuMemory);
                        var previous = image;
                        image = copied;
                        previous.Dispose();
                    }
                    if (!Current())
                    {
                        if (request.Cancellation.IsCancellationRequested)
                        {
                            reason = "image-source-cancelled";
                        }

                        return false;
                    }
                    result = new(image, held, request.Cancellation, registry);
                    image = null;
                    held = null;
                    reason = "original-image-acquired";
                    return true;
                    bool Current() => held?.IsCurrent == true && !request.Cancellation.IsCancellationRequested;
                }
                catch (OperationCanceledException) { reason = "image-source-cancelled"; return false; }
                catch (OriginalImageRequiresStandardDecoderException error)
                {
                    reason = StandardWicRequiredPrefix + error.Message;
                    return false;
                }
                catch (Exception error) { reason = OriginalFailurePrefix + error.GetType().Name + ":" + error.Message; return false; }
                finally { try { image?.Dispose(); } finally { held?.Dispose(); } }
            }
            return false;
        }
        internal static bool TryAcceptOwnership(IOriginalImageLease image, OriginalImageReadRequest request)
            => image is OwnedOriginalImage owned && owned.TryAccept(request);

        internal static IOriginalImageLease OwnOriginal(OriginalImageReadRequest request,
            OriginalImageDescription description, ushort[] samples, ushort[] alpha)
        {
            ValidateOriginal(description, samples, alpha);
            var claim = request.CpuMemory?.Reserve(checked((samples.Length + (long)alpha.Length) * 2L + description.SourceColor.IccByteLength),
                "original-provider-storage", alreadyAllocated: true);
            try
            {
                var owned = new OwnedOriginalImage(request, description, samples, alpha, claim);
                claim?.Commit();
                claim = null;
                return owned;
            }
            finally { claim?.Dispose(); }
        }

        internal static IOriginalImageLease SnapshotOriginal(OriginalImageDescription description, ReadOnlyMemory<ushort> samples,
            ReadOnlyMemory<ushort> alpha, ICpuResourceMemoryBudget? memory)
        {
            ValidateOriginal(description, samples, alpha);
            var budget = memory?.Reserve(checked((samples.Length + (long)alpha.Length) * 2L + description.SourceColor.IccByteLength),
                "original-provider-snapshot");
            try
            {
                var copied = new OwnedOriginalImage(null, description, samples.ToArray(), alpha.ToArray(), budget);
                budget?.Commit();
                budget = null;
                return copied;
            }
            finally { budget?.Dispose(); }
        }

        private static void ValidateOriginal(OriginalImageDescription d, ReadOnlyMemory<ushort> samples, ReadOnlyMemory<ushort> alpha)
        {
            var pixels = checked((long)d.Width * d.Height);
            if (d.Width < 1 || d.Height < 1 || pixels > Array.MaxLength / 4 || samples.Length != pixels * 4
                || d.SampleDepth is not (8 or 16) || d.OriginalIndexDepth is not (0 or 1 or 2 or 4 or 8)
                || !Enum.IsDefined(d.Model) || !Enum.IsDefined(d.SampleAlpha) || !Enum.IsDefined(d.OriginalAlpha) || d.SourceColor is null
                || d.AcquisitionId == Guid.Empty
                || d.Dpi is { } dpi && (!float.IsFinite(dpi.X) || !float.IsFinite(dpi.Y) || dpi.X <= 0 || dpi.Y <= 0)
                || d.Model == ImageDeviceColorModel.Rgb && !alpha.IsEmpty
                || d.Model == ImageDeviceColorModel.Cmyk && (alpha.Length != 0 && alpha.Length != pixels || d.SampleAlpha == AlphaMode.Premultiplied
                    || (alpha.IsEmpty ? d.SampleAlpha != AlphaMode.Opaque : d.SampleAlpha != AlphaMode.Straight))
                || d.SourceColor.Kind == OriginalImageColorKind.AssumedSrgb && d.Model != ImageDeviceColorModel.Rgb)
            {
                throw new ArgumentException("original-image-storage-invalid");
            }
        }
        private sealed class OwnedOriginalImage(OriginalImageReadRequest? request, OriginalImageDescription description, ushort[] samples, ushort[] alpha,
            ICpuResourceMemoryAllocation? claim) : IOriginalImageLease
        {
            // 受け取りは同じ要求で一度だけ行う。受け取り後は要求や取消元を画像に保持しない。
            internal bool TryAccept(OriginalImageReadRequest expected)
                => ReferenceEquals(Interlocked.CompareExchange(ref request, null, expected), expected);
            public OriginalImageDescription Description => description;
            public ReadOnlyMemory<ushort> Samples => samples;
            public ReadOnlyMemory<ushort> SeparateAlpha => alpha;
            public void Dispose()
            {
                Interlocked.Exchange(ref request, null);
                samples = [];
                alpha = [];
                Interlocked.Exchange(ref claim, null)?.Dispose();
            }
        }
    }
}

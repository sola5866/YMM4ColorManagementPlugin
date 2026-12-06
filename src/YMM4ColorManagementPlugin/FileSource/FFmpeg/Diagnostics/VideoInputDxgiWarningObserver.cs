// DXGIの警告を収集し、GPU資源の問題を観測する。
using Vortice.DXGI;
using Vortice.DXGI.Debug;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics
{
    internal sealed record VideoInputDxgiWarning(
        string Producer,
        string Category,
        string Severity,
        int Id,
        string Description);

    internal sealed class VideoInputDxgiWarningObserver : IDisposable
    {
        private readonly IDXGIInfoQueue queue;
        private readonly string probeMarker;
        private readonly ulong dxgiBaseline;
        private readonly ulong directXBaseline;
        private bool disposed;

        private VideoInputDxgiWarningObserver(
            IDXGIInfoQueue queue,
            string probeMarker,
            ulong dxgiBaseline,
            ulong directXBaseline,
            bool probeDetected,
            string verificationDetail)
        {
            this.queue = queue;
            this.probeMarker = probeMarker;
            this.dxgiBaseline = dxgiBaseline;
            this.directXBaseline = directXBaseline;
            ProbeDetected = probeDetected;
            VerificationDetail = verificationDetail;
        }

        internal bool ProbeDetected
        {
            get;
        }
        internal string VerificationDetail
        {
            get;
        }

        internal static bool TryCreate(
            out VideoInputDxgiWarningObserver? observer,
            out string? failure)
        {
            observer = null;
            failure = null;
            IDXGIInfoQueue? queue = null;
            try
            {
                queue = DXGI.DXGIGetDebugInterface1<IDXGIInfoQueue>();
                var dxgiBaseline = queue.GetNumStoredMessages(DXGI.DebugDxgi);
                var directXBaseline = queue.GetNumStoredMessages(DXGI.DebugDx);
                var appBaseline = queue.GetNumStoredMessages(DXGI.DebugApp);
                var marker = "YMM4ColorManagementPlugin.FileSource.FFmpeg.ColorManagement controlled warning probe "
                    + Environment.ProcessId + " " + Guid.NewGuid().ToString("N");

                queue.AddApplicationMessage(InfoQueueMessageSeverity.Warning, marker);
                var appProbeDetected = ContainsMessage(queue, DXGI.DebugApp, appBaseline, marker);
                var dxgiFilterVerified = IsUnfilteredProducer(
                    queue, DXGI.DebugDxgi, out var dxgiFilterState);
                var directXFilterVerified = IsUnfilteredProducer(
                    queue, DXGI.DebugDx, out var directXFilterState);
                var verificationDetail = $"appProbe={appProbeDetected}; "
                    + $"dxgi={dxgiFilterState}; directX={directXFilterState}";

                observer = new VideoInputDxgiWarningObserver(
                    queue,
                    marker,
                    dxgiBaseline,
                    directXBaseline,
                    appProbeDetected && dxgiFilterVerified && directXFilterVerified,
                    verificationDetail);
                queue = null;
                return true;
            }
            catch (Exception error)
            {
                failure = $"{error.GetType().Name}: {error.Message}";
                return false;
            }
            finally
            {
                queue?.Dispose();
            }
        }

        internal (IReadOnlyCollection<VideoInputDxgiWarning> Warnings, string? Failure) Complete()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            try
            {
                var warnings = new List<VideoInputDxgiWarning>();
                CollectWarnings(DXGI.DebugDxgi, dxgiBaseline, "DXGI", warnings);
                CollectWarnings(DXGI.DebugDx, directXBaseline, "DirectX", warnings);
                return (warnings, null);
            }
            catch (Exception error)
            {
                return (Array.Empty<VideoInputDxgiWarning>(),
                    $"{error.GetType().Name}: {error.Message}");
            }
            finally
            {
                Dispose();
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            queue.Dispose();
        }

        private static bool IsUnfilteredProducer(
            IDXGIInfoQueue queue,
            Guid producer,
            out string state)
        {
            var limit = queue.GetMessageCountLimit(producer);
            var filter = queue.GetStorageFilter(producer);
            if (filter is null)
            {
                state = $"limit={limit}; filter=null";
                return false;
            }
            state = $"limit={limit}; allow={Describe(filter.AllowList)}; deny={Describe(filter.DenyList)}";
            return limit != 0
                && IsEmpty(filter.AllowList)
                && DoesNotDenyWarningOrHigher(filter.DenyList);
        }

        private static string Describe(InfoQueueFilterDescription value) =>
            $"categories:{value.Categories?.Length ?? 0},"
            + $"severities:[{string.Join(',', value.Severities ?? [])}],"
            + $"ids:{value.Ids?.Length ?? 0}";

        private static bool DoesNotDenyWarningOrHigher(InfoQueueFilterDescription value) =>
            (value.Categories?.Length ?? 0) == 0
            && (value.Ids?.Length ?? 0) == 0
            && (value.Severities ?? []).All(severity => severity > InfoQueueMessageSeverity.Warning);

        private static bool IsEmpty(InfoQueueFilterDescription value) =>
            (value.Categories?.Length ?? 0) == 0
            && (value.Severities?.Length ?? 0) == 0
            && (value.Ids?.Length ?? 0) == 0;

        private static bool ContainsMessage(
            IDXGIInfoQueue queue,
            Guid producer,
            ulong baseline,
            string description)
        {
            var count = queue.GetNumStoredMessages(producer);
            for (var index = baseline; index < count; index++)
            {
                if (string.Equals(queue.GetMessage(producer, index).Description,
                        description, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private void CollectWarnings(
            Guid producer,
            ulong baseline,
            string producerName,
            ICollection<VideoInputDxgiWarning> destination)
        {
            var count = queue.GetNumStoredMessages(producer);
            for (var index = baseline; index < count; index++)
            {
                var message = queue.GetMessage(producer, index);
                if (string.Equals(message.Description, probeMarker, StringComparison.Ordinal)
                    || message.Severity > InfoQueueMessageSeverity.Warning)
                {
                    continue;
                }

                var description = message.Description ?? string.Empty;
                if (description.Length > 2048)
                {
                    description = description[..2048];
                }

                destination.Add(new VideoInputDxgiWarning(
                    producerName,
                    message.Category.ToString(),
                    message.Severity.ToString(),
                    message.Id,
                    description));
            }
        }
    }
}

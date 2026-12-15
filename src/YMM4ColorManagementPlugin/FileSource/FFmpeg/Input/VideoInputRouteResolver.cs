using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.D3D11;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Routing
{
    // GPU の再構成経路を一つ所有する。ソフトウェアで復号した画素は未変換の入力として受け取る。
    internal sealed class VideoInputRouteResolver : IDisposable
    {
        private readonly D3D11SourceRgbVideoInputRoute route;
        private bool disposed;
        private VideoInputRouteResolver(D3D11SourceRgbVideoInputRoute route) => this.route = route;
        internal D3D11SourceRgbVideoInputRoute Route => route;
        internal bool HasGpuRoute => true;
        internal long? GpuAdapterLuid => route.AdapterLuid;
        internal bool IsGpuSubmissionStopped => route.IsGpuSubmissionStopped;

        internal static VideoInputRouteResolver ResolveCurrent(ID2D1DeviceContext context, bool? enableGpuRoute = null, InputMemoryHost? memoryHost = null)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (enableGpuRoute == false)
            {
                throw new NotSupportedException("video-input-gpu-disabled: Canonical video input requires GPU processing.");
            }

            try
            {
                if (context.NativePointer == 0)
                {
                    throw new ObjectDisposedException(nameof(context));
                }

                return new(D3D11SourceRgbVideoInputRoute.Create(context, memoryHost));
            }
            catch (Exception error)
            {
                throw new NotSupportedException("video-input-gpu-unavailable: Canonical video input requires an available GPU route.", error);
            }
        }
        internal ResolvedInputExecutionRoute Resolve(DecodedFrameSelection selection, SourceRgbReconstructionPlan plan, bool hardwareDecoder)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentNullException.ThrowIfNull(selection);
            ArgumentNullException.ThrowIfNull(plan);
            var route = this.route;
            if (selection.GpuInput is null && !route.Capability.Supports(plan))
            {
                throw new NotSupportedException("video-input-gpu-plan-unsupported: No GPU route supports the selected raw frame plan.");
            }

            return new(hardwareDecoder ? VideoInputDecodeKind.Hardware : VideoInputDecodeKind.Software,
                VideoInputExecutionRouteKind.GpuCanonical,
                selection.GpuInput is null ? VideoInputPublicationTransfer.SameDeviceTexture : VideoInputPublicationTransfer.CrossDeviceCopy,
                route.Selection.ProviderId, plan);
        }
        internal VideoInputExecutionResult Execute(DecodedFrame frame, SourceRgbReconstructionPlan plan,
            VideoInputExecutionContext context = VideoInputExecutionContext.Preview)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return route.Execute(frame, plan, context);
        }
        internal VideoInputExecutionResult Execute(DecodedFrame frame,
            VideoInputExecutionContext context, ResolvedInputExecutionRoute resolved,
            (long Device, long Queue)? orderedDestination = null, Action<Task>? trackOrderedCleanup = null)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentNullException.ThrowIfNull(resolved);
            if (resolved.Canonicalization != VideoInputExecutionRouteKind.GpuCanonical
                || resolved.Publication != VideoInputPublicationTransfer.SameDeviceTexture
                || resolved.ProviderId != route.Selection.ProviderId)
            {
                throw new InvalidOperationException("The resolved execution route does not match this raw frame plan.");
            }

            return route.Execute(frame, resolved.Plan, context, orderedDestination, trackOrderedCleanup);
        }
        internal VideoInputExecutionResult ExecuteGpuSelection(DecodedFrameSelection selection,
            VideoInputExecutionContext context, ResolvedInputExecutionRoute resolved, D3D11SourceRgbReconstructionOptions? decodedGpuOptions,
            (long Device, long Queue)? orderedDestination = null, Action<Task>? trackOrderedCleanup = null,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentNullException.ThrowIfNull(selection);
            ArgumentNullException.ThrowIfNull(resolved);
            if (resolved.Canonicalization != VideoInputExecutionRouteKind.GpuCanonical
                || resolved.Publication != VideoInputPublicationTransfer.CrossDeviceCopy
                || resolved.ProviderId != route.Selection.ProviderId)
            {
                throw new InvalidOperationException("The selected GPU frame does not match its resolved route.");
            }

            return route.ExecuteGpuSelection(selection, resolved.Plan, context, decodedGpuOptions,
                orderedDestination, trackOrderedCleanup, cancellationToken);
        }
        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            route.Dispose();
        }
    }
}

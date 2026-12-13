using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
// 公開フレームを差し替えても安定したDirect2D出力を提供する。
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput
{
    internal sealed class Direct2DOutputGraph : IDisposable
    {
        private readonly AffineTransform2D transform;
        private readonly ID2D1Bitmap1 placeholder;
        private readonly ID2D1Image output;
        private Action? currentGraphDisconnected;
        private int disposed;

        internal Direct2DOutputGraph(ID2D1DeviceContext context, Action<string, IDisposable>? constructionStep = null)
        {
            ArgumentNullException.ThrowIfNull(context);
            AffineTransform2D? createdTransform = null;
            ID2D1Bitmap1? createdPlaceholder = null;
            ID2D1Image? createdOutput = null;
            try
            {
                createdTransform = new AffineTransform2D(context);
                constructionStep?.Invoke("transform-created", createdTransform);
                createdTransform.TransformMatrix = Matrix3x2.Identity;
                createdPlaceholder = CreatePlaceholder(context);
                constructionStep?.Invoke("placeholder-created", createdPlaceholder);
                createdTransform.SetInput(0, createdPlaceholder, true);
                createdOutput = createdTransform.Output;
                constructionStep?.Invoke("output-created", createdOutput);
                transform = createdTransform;
                placeholder = createdPlaceholder;
                output = createdOutput;
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                InputResourceCleanup.TryDispose(() => createdOutput?.Dispose(), errors);
                if (createdTransform is not null)
                {
                    InputResourceCleanup.TryDispose(() => createdTransform.SetInput(0, null, true), errors);
                    InputResourceCleanup.TryDispose(createdTransform.Dispose, errors);
                }
                InputResourceCleanup.TryDispose(() => createdPlaceholder?.Dispose(), errors);
                if (errors.Count > 1)
                {
                    throw new AggregateException("Direct2D output graph initialization and cleanup failed.", errors);
                }

                throw;
            }
        }

        internal ID2D1Image Output
        {
            get
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                return output;
            }
        }

        internal void BindCandidate(SourceRgbPublicationCandidate candidate)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (candidate.Resource is not ID2D1Bitmap1 bitmap)
            {
                throw new ArgumentException("The candidate is not a Direct2D bitmap.", nameof(candidate));
            }

            var previous = transform.GetInput(0);
            var previousGraphDisconnected = currentGraphDisconnected;
            Action? nextGraphDisconnected = null;
            var connected = false;
            var committed = false;
            try
            {
                candidate.BindOutputConnection(
                    () =>
                    {
                        transform.SetInput(0, bitmap, true);
                        try
                        {
                            nextGraphDisconnected = candidate.TakeLocalGraphDisconnectOwnership();
                        }
                        catch
                        {
                            transform.SetInput(0, previous, true);
                            throw;
                        }
                        currentGraphDisconnected = nextGraphDisconnected;
                        connected = true;
                    },
                    () =>
                    {
                        if (!connected || committed)
                        {
                            throw new InvalidOperationException("The output connection cannot be committed in its current state.");
                        }

                        committed = true;
                        previousGraphDisconnected?.Invoke();
                    },
                    () =>
                    {
                        transform.SetInput(0, previous, true);
                        currentGraphDisconnected = previousGraphDisconnected;
                        connected = false;
                        nextGraphDisconnected?.Invoke();
                    },
                    previous);
            }
            catch
            {
                previous.Dispose();
                throw;
            }
        }

        internal void BindStandard(ID2D1Bitmap1 bitmap, Matrix3x2 geometry)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            transform.SetInput(0, bitmap, true);
            transform.TransformMatrix = geometry;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            var errors = new List<Exception>();
            InputResourceCleanup.TryDispose(() =>
            {
                transform.SetInput(0, null, true);
                Interlocked.Exchange(ref currentGraphDisconnected, null)?.Invoke();
            }, errors);
            InputResourceCleanup.TryDispose(output.Dispose, errors);
            InputResourceCleanup.TryDispose(placeholder.Dispose, errors);
            InputResourceCleanup.TryDispose(transform.Dispose, errors);
            if (errors.Count != 0)
            {
                throw new AggregateException("The Direct2D output graph could not be fully disposed.", errors);
            }
        }

        private static ID2D1Bitmap1 CreatePlaceholder(ID2D1DeviceContext context)
        {
            var pixel = new float[4];
            var pinned = GCHandle.Alloc(pixel, GCHandleType.Pinned);
            try
            {
                return context.CreateBitmap(
                    new SizeI(1, 1),
                    pinned.AddrOfPinnedObject(),
                    sizeof(float) * 4,
                    CanonicalDirect2DBitmapFormat.CreateProperties());
            }
            finally
            {
                pinned.Free();
            }
        }
    }
}

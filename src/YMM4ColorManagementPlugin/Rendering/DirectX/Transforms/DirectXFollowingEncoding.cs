using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Runtime.ExceptionServices;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    internal sealed class DirectXFollowingEncodingRequest(Func<EffectColorState, GpuEncodingProgram?> resolve) : IDisposable
    {
        internal GpuEncodingProgram? Program
        {
            get; private set;
        }
        internal DirectXFollowingEncodingBuffers.Claim? Pending;
        internal ExceptionDispatchInfo? Failure;
        internal void Prepare(EffectColorState state)
        {
            try
            {
                Program = state.ProcessingEncoding.IsCanonical ? null : resolve(state);
            }
            catch (Exception error) { Failure = ExceptionDispatchInfo.Capture(error); }
        }
        internal void Authorize(DirectXTransformOutputLease accepted)
        {
            Pending?.Authorize(accepted);
        }
        internal DirectXFollowingEncodingBuffers.Claim? Take()
        {
            var value = Pending;
            Pending = null;
            if (value is null)
            {
                Failure?.Throw();
            }
            else
            {
                value.Failure ??= Failure;
            }

            return value;
        }
        public void Dispose()
        {
            var value = Pending;
            Pending = null;
            value?.Dispose();
        }
    }

    // 画素単位の処理スロットごとにキャッシュを一つ持つ。待機時はフレームやトランザクション、グラフを保持しない。
    // 後続出力の利用が終わるまで、一つの要求がキャッシュを排他的に所有する。
    internal sealed class DirectXFollowingEncodingBuffers : IDisposable
    {
        internal static Action<string, FrameStamp, nint>? ProbeForTests;
        internal static Action<ColorEncodingInputCapture, ColorEncodingCandidate>? ConfigureForTests;
        internal static Action? BeforeCandidateCreateForTests;
        private static readonly HashSet<object> unknown = [];
        private readonly ColorEncodingSlotResources resources = new();
        private ColorEncodingInputCapture? capture;
        private ColorEncodingCandidate? candidate;
        private bool busy, closed;
        internal Claim? TryAcquire(ID3D11Device1 device, ID2D1DeviceContext context, ID3D11DeviceContext1 queue,
            ColorFrameInfo header, GpuEncodingProgram program, long deviceGeneration, NumericPixelPolicy numericPolicy = NumericPixelPolicy.Strict, bool inlineRecovery = false)
        {
            if (closed || busy || !DirectXColorEncodingFrameFactory.CanExecutePointOperation(header))
            {
                return null;
            }

            var geometry = new FrameRasterGeometry(header.DrawingBounds, header.DrawingBounds, header.DrawingBounds);
            if (capture is not null && (capture.Geometry.DrawingBounds != geometry.DrawingBounds || capture.Geometry.LayoutBounds != geometry.LayoutBounds
                || capture.Geometry.SemanticBounds != geometry.SemanticBounds))
            {
                candidate?.Dispose();
                candidate = null;
                capture.Dispose();
                capture = null;
            }
            if (capture is null)
            {
                capture = ColorEncodingInputCapture.Create(device, context, geometry);
                capture.BindContextsForReuse(context, queue);
            }
            // 確保に失敗した場合も取得済みのキャプチャは次の試行に使える。
            // 両方がそろった時点で一組の初期化が完了する。
            if (candidate is null)
            {
                BeforeCandidateCreateForTests?.Invoke();
                candidate = ColorEncodingCandidate.Create(device, context, geometry.StorageWidth, geometry.StorageHeight);
            }
            var shader = resources.Acquire(device, deviceGeneration, program, ColorEncodingDirection.Encode, false, normalizeTransparentAlpha: true, numericPolicy: numericPolicy, inlineRecovery: inlineRecovery);
            ConfigureForTests?.Invoke(capture, candidate!);
            busy = true;
            return new(this, header, program, context.NativePointer, queue.NativePointer, shader);
        }
        internal sealed class Claim(DirectXFollowingEncodingBuffers owner, ColorFrameInfo original, GpuEncodingProgram program,
            nint contextIdentity, nint queueIdentity, ColorEncodingResources shader) : IDisposable
        {
            private DirectXTransformOutputLease? upstream;
            private ColorFrameInfo? acceptedHeader;
            private ColorEncodingValidationBatch? batch;
            private long epoch;
            private nint graphIdentity;
            private bool authorized, ended, adopted;
            internal bool IsAdopted => adopted;
            internal ExceptionDispatchInfo? Failure;
            internal ColorEncodingInputCapture Capture => owner.capture!;
            internal ColorEncodingCandidate Candidate => owner.candidate!;
            internal void Submit(ID2D1DeviceContext context, ID3D11DeviceContext1 queue, ID2D1Image image, ColorEncodingValidationBatch validation)
            {
                if (ended || batch is not null || context.NativePointer != contextIdentity || queue.NativePointer != queueIdentity)
                {
                    throw new InvalidOperationException("following-encoding-submission-mismatch");
                }

                batch = validation;
                epoch = Candidate.ValidationEpoch;
                graphIdentity = image.NativePointer;
                validation.SubmitFollowingEncoding(context, image, Capture, Candidate, shader);
                ProbeForTests?.Invoke("submitted", original.Frame, queueIdentity);
            }
            internal void BindSource(DirectXTransformOutputLease output)
            {
                if (ended || upstream is not null || output.Info.Frame != original.Frame || output.Info.Context != original.Context)
                {
                    throw new InvalidOperationException("following-encoding-source-mismatch");
                }

                upstream = (DirectXTransformOutputLease)output.Retain();
                acceptedHeader = output.Info;
                Failure ??= batch?.DeferredFailure;
            }
            internal void Authorize(DirectXTransformOutputLease output)
            {
                if (upstream is null || acceptedHeader is null || !FrameBorrow.Matches(acceptedHeader, output.Info))
                {
                    throw new InvalidOperationException("following-encoding-acceptance-mismatch");
                }

                authorized = true;
                ProbeForTests?.Invoke("source-accepted", original.Frame, queueIdentity);
            }
            internal bool Matches(IManagedEffectTransaction tx, ID2D1DeviceContext context, ID3D11DeviceContext1 queue,
                ID2D1Image image, GpuEncodingProgram actual, NumericPixelPolicy numericPolicy = NumericPixelPolicy.Strict, bool inlineRecovery = false)
            {
                var h = tx.Input.Info;
                return shader.NumericPolicy == numericPolicy && shader.GeneratesFinitePixels == inlineRecovery && !ended && !adopted && authorized && tx.IsCurrent && context.NativePointer == contextIdentity && queue.NativePointer == queueIdentity
                    && h.Frame == original.Frame && h.Context == original.Context && h.Binding == original.Binding
                    && h.PixelEncoding.IsCanonical && h.Stage == FrameStage.CanonicalWorking && h.Precision == original.Precision
                    && h.SemanticBounds == original.DrawingBounds && h.DrawingBounds == original.DrawingBounds && h.LayoutBounds == original.DrawingBounds
                    && h.RasterBounds == original.RasterBounds && h.Storage == original.Storage
                    && image.NativePointer == graphIdentity && Candidate.ValidationEpoch == epoch
                    && actual.Plan.MatchesPreparation(program.Plan) && actual.MatchesSource(program)
                    && actual.ResolvedDescription == program.ResolvedDescription;
            }
            internal void Accept(ID3D11DeviceContext1 queue, CancellationToken cancellation)
            {
                if (ended || adopted || !authorized || queue.NativePointer != queueIdentity || batch is null)
                {
                    throw new InvalidOperationException("following-encoding-adoption-mismatch");
                }

                ProbeForTests?.Invoke("adopting", original.Frame, queueIdentity);
                Failure?.Throw();
                Candidate.AcceptFollowingEncoding(queue, batch, epoch, cancellation);
                adopted = true;
                ProbeForTests?.Invoke("encode-accepted", original.Frame, queueIdentity);
            }
            internal void RequireRetired()
            {
                Capture.RequireRetired();
                Candidate.RequireRetired();
            }
            internal ComObject[] NativeReferences() => Capture.GetNativeForIsolation().Concat(Candidate.GetNativeForIsolation()).Concat(owner.resources.GetNativeForIsolation()).ToArray();
            internal void Isolate()
            {
                if (ended)
                {
                    return;
                }

                NativeResourceIsolation.Retain(NativeReferences());
                Candidate.DetachAfterIsolation();
                Capture.DetachAfterIsolation();
                owner.resources.DetachAfterIsolation();
                owner.closed = true;
                ended = true;
                lock (unknown)
                {
                    unknown.Add(this);
                }

                var source = upstream;
                upstream = null;
                acceptedHeader = null;
                batch = null;
                if (source is not null)
                {
                    source.RequestHandoff();
                    source.Dispose();
                }
            }
            public void Dispose()
            {
                if (ended)
                {
                    return;
                }
                // キャッシュが完全に待機状態になってから、最後の CST 参照を返す。
                // その返却中に親の画素単位処理用の生成器が同期的に閉じる場合がある。
                try
                {
                    RequireRetired();
                    Capture.ResetAfterRetirement();
                    Candidate.ResetAfterRetirement();
                }
                catch (Exception cleanup)
                {
                    var errors = new List<Exception>();
                    if (Failure is not null)
                    {
                        errors.Add(Failure.SourceException);
                    }

                    errors.Add(cleanup);
                    try
                    {
                        Isolate();
                    }
                    catch (Exception isolation) { errors.Add(isolation); }
                    if (errors.Count > 1)
                    {
                        throw new AggregateException("Following encoding return failed.", errors);
                    }

                    throw;
                }
                var source = upstream;
                upstream = null;
                acceptedHeader = null;
                batch = null;
                ended = true;
                owner.busy = false;
                source?.Dispose();
            }
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            if (busy)
            {
                throw new InvalidOperationException("following-encoding-cache-still-owned");
            }

            candidate?.Dispose();
            capture?.Dispose();
            resources.Dispose();
            candidate = null;
            capture = null;
            closed = true;
        }
    }
}

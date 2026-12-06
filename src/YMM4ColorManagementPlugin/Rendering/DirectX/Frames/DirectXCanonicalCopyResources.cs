using YMM4ColorManagementPlugin.PluginApi.Frames;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    // コピー用ストレージ一つが、出力の利用がすべて終わるまで独立して所有する。
    // 識別子の所有者は未使用の作業領域を最大一組保持する。使用中のフレーム、公開結果、上流グラフはキャッシュしない。
    internal sealed class DirectXCanonicalCopyResources : IDisposable
    {
        private ID2D1DeviceContext? context;
        private readonly DirectXFrameIdentityOwner identity;
        internal ID3D11Device1 Device = null!;
        internal ID3D11DeviceContext1 Queue = null!;
        internal ID2D1Multithread Protection = null!;
        private ID3D11Multithread? d3dProtection;
        internal ColorEncodingInputCapture? Capture;
        internal ColorEncodingCandidate? Candidate;
        internal ColorEncodingResources? Resources;
        private bool closed;
        private GpuEncodingProgram? preparedProgram;
        private bool identityProgram;
        private ColorEncodingDirection programDirection;
        private bool constructedIdentity;
        private static long created, reused, surfacesCreated;
        internal static long Created => Interlocked.Read(ref created);
        internal static long Reused => Interlocked.Read(ref reused);
        internal static long SurfacesCreated => Interlocked.Read(ref surfacesCreated);

        internal DirectXCanonicalCopyResources(DirectXFrameIdentityOwner owner, ID2D1DeviceContext borrowed)
        {
            identity = owner;
            try
            {
                context = owner.RetainContext(borrowed);
                owner.RetainQueue(borrowed, out Device, out var queue);
                using (queue)
                {
                    Queue = queue.QueryInterface<ID3D11DeviceContext1>();
                }

                using var factory = context.Factory;
                Protection = factory.QueryInterface<ID2D1Multithread>();
                d3dProtection = Queue.QueryInterface<ID3D11Multithread>();
                RequireProtected();
                Interlocked.Increment(ref created);
            }
            catch (Exception primary)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }
        internal void RequireProtected()
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (!Protection.MultithreadProtected || !d3dProtection!.GetMultithreadProtected())
            {
                throw new InvalidOperationException("Canonical copy requires protected native execution.");
            }
        }
        // 前回のストレージの利用がすべて終わった後、ネイティブ資源を保護するロック内で呼び出す。
        internal void Prepare(ID2D1DeviceContext dc, FrameRasterGeometry geometry, long generation, GpuEncodingProgram program, bool identityProgram = true, ColorEncodingDirection direction = ColorEncodingDirection.Decode, bool constructedIdentity = false, bool captureOnly = false)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (dc.NativePointer == 0 || dc.NativePointer != context!.NativePointer)
            {
                throw new InvalidOperationException("Canonical copy workspace context changed.");
            }

            Resources?.RequireReusable();
            if (Capture is not null && SameGeometry(Capture.Geometry, geometry))
            {
                Capture.ResetAfterRetirement();
                Candidate?.ResetAfterRetirement();
                Interlocked.Increment(ref reused);
            }
            else
            {
                Candidate?.Dispose();
                Candidate = null;
                Capture?.Dispose();
                Capture = null;
                // 二つのネイティブ資源の返却が成功してから、旧サイズ分の予約枠を戻す。
                // 返却に失敗した場合は、元の予約トークンを Isolate() で隔離できるように保持する。
                Capture = ColorEncodingInputCapture.Create(Device, dc, geometry, identity);
                Capture.BindContextsForReuse(dc, Queue);
                Interlocked.Increment(ref surfacesCreated);
            }
            if (captureOnly)
            {
                Candidate?.Dispose();
                Candidate = null;
                Resources?.Dispose();
                Resources = null;
                return;
            }
            Candidate ??= ColorEncodingCandidate.Create(Device, dc, geometry.StorageWidth, geometry.StorageHeight, knownIdentity: identity, pixelFormat: PixelFormat.Rgba32Float);
            if (Resources is not null && (!preparedProgram!.MatchesProgram(program) || this.identityProgram != identityProgram || programDirection != direction || this.constructedIdentity != constructedIdentity))
            {
                Resources.Dispose();
                Resources = null;
            }
            Resources ??= ColorEncodingResources.Create(Device, generation, program, direction, identity: identityProgram, numericStorage: ColorEncodingNumericStorage.Rgb32,
                numericPolicy: constructedIdentity ? NumericPixelPolicy.StandardCompatible : NumericPixelPolicy.Strict, inlineRecovery: constructedIdentity);
            preparedProgram = program;
            this.identityProgram = identityProgram;
            programDirection = direction;
            this.constructedIdentity = constructedIdentity;
        }
        private static bool SameGeometry(FrameRasterGeometry a, FrameRasterGeometry b) =>
            a.SemanticBounds == b.SemanticBounds && a.DrawingBounds == b.DrawingBounds && a.LayoutBounds == b.LayoutBounds
            && a.RasterBounds == b.RasterBounds && a.StorageWidth == b.StorageWidth && a.StorageHeight == b.StorageHeight;
        internal void ResetForIdle()
        {
            RequireProtected();
            var protection = Protection;
            try
            {
                protection.Enter();
                try
                {
                    Capture?.ResetAfterRetirement();
                    Candidate?.ResetAfterRetirement();
                    Resources?.RequireReusable();
                }
                finally { protection.Leave(); }
            }
            catch { Isolate(); throw; }
        }
        internal void Isolate()
        {
            if (closed)
            {
                return;
            }

            NativeResourceIsolation.Retain(new ComObject?[] { d3dProtection, Protection, Queue, Device, context }
                .OfType<ComObject>().Where(x => x.NativePointer != 0)
                .Concat(Capture?.GetNativeForIsolation() ?? []).Concat(Candidate?.GetNativeForIsolation() ?? [])
                .Concat(Resources?.GetNativeForIsolation() ?? []).ToArray());
            Capture?.DetachAfterIsolation();
            Candidate?.DetachAfterIsolation();
            Resources?.DetachAfterIsolation();
            Capture = null;
            Candidate = null;
            Resources = null;
            d3dProtection = null;
            Protection = null!;
            Queue = null!;
            Device = null!;
            context = null;
            closed = true;
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            try
            {
                Capture?.RequireRetired();
                Candidate?.RequireRetired();
                Resources?.RequireReusable();
            }
            catch { Isolate(); throw; }
            var errors = new List<Exception>();
            foreach (var value in new IDisposable?[] { Candidate, Capture, Resources, d3dProtection, Protection, Queue, Device, context })
            {
                try
                {
                    value?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count != 0)
            {
                Isolate();
                throw new AggregateException("Canonical copy workspace cleanup failed.", errors);
            }
            Capture = null;
            Candidate = null;
            Resources = null;
            d3dProtection = null;
            Protection = null!;
            Queue = null!;
            Device = null!;
            context = null;
            closed = true;
        }
    }
}

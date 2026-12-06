using SharpGen.Runtime;
using Vortice;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11
{
    // 変換パラメーターは不変。完了確認済みのネイティブスロットが、エフェクトと登録を一組で所有する。
    // 候補の検査が受理するまで、未公開の出力に負のアルファの検証理由を保持する。
    internal sealed class ColorEncodingDrawing : IDisposable
    {
        private readonly ID2D1Factory1? factory; private readonly Guid effectId = Guid.NewGuid();
        private readonly Registration? registration;
        private bool returned;
        private ID2D1Effect? effect;
        private bool registered, closed;
        internal ID2D1Effect Effect => !closed && effect is not null ? effect : throw new ObjectDisposedException(nameof(ColorEncodingDrawing));
        internal string Key
        {
            get;
        }
        internal ColorEncodingPlan? DeferredDecodePlan
        {
            get; init;
        }
        internal ColorEncodingExecutionKey? ExecutionKey
        {
            get;
        }
        internal bool GeneratesFinitePixels
        {
            get;
        }
        internal Guid EffectIdForTests => effectId;
        internal static Action? BeforeSharedEffectDisposeForTests;
        internal static Action? BeforeUnregisterForTests;
        internal static Action? BeforeSharedEffectCreateForTests;
        internal ColorEncodingDrawing(ID2D1DeviceContext context, GpuEncodingProgram program, ColorEncodingDirection direction, string key, bool inlineRecovery = false,
            ColorEncodingNumericStorage storagePolicy = ColorEncodingNumericStorage.Legacy16)
            : this(context, key, ColorEncodingGpuProgramBuilder.BuildOrdinaryPixelStage(program, direction, inlineRecovery, storagePolicy), inlineRecovery) { }
        internal ColorEncodingDrawing(ID2D1DeviceContext context, GpuEncodingProgram program, ColorEncodingDirection direction, ColorEncodingExecutionKey key, bool inlineRecovery = false,
            ColorEncodingNumericStorage storagePolicy = ColorEncodingNumericStorage.Legacy16)
            : this(context, "", key.DrawingSource ?? ColorEncodingGpuProgramBuilder.BuildOrdinaryPixelStage(program, direction, inlineRecovery, storagePolicy), inlineRecovery)
        {
            ExecutionKey = key;
        }
        internal static ColorEncodingDrawing CreateRgbIdentityRecovery(ID2D1DeviceContext context, GpuEncodingProgram program)
            => new(context, "rgb-identity-recovery", ColorEncodingGpuProgramBuilder.BuildRgbIdentityRecoveryStage(program), true);

        internal static ColorEncodingDrawing CreateBgra8WriterQuantizer(ID2D1DeviceContext context)
            => new(context, "writer-bgra8-quantization", """
            uint Ymm4EncodingApply(float4 pixel, out float4 result)
            {
                float alpha = saturate(pixel.a);
                float3 premultiplied = clamp(pixel.rgb, 0.0, alpha);
                result = floor(float4(premultiplied, alpha) * 255.0 + 0.5) / 255.0;
                return 0u;
            }
            """);

        private ColorEncodingDrawing(ID2D1DeviceContext context, string key, string stage, bool inlineRecovery = false)
            : this(context, key, EncodingShaderCompiler.PrepareDrawingSource(stage, inlineRecovery).ToArray(), inlineRecovery) { }
        private ColorEncodingDrawing(ID2D1DeviceContext context, string key, byte[] bytes, bool inlineRecovery)
        {
            Key = key;
            GeneratesFinitePixels = inlineRecovery;
            var shaderId = Guid.NewGuid();
            using var raw = context.Factory;
            factory = raw.QueryInterface<ID2D1Factory1>();
            try
            {
                factory.RegisterEffect(() => new Implementation(bytes, shaderId), effectId);
                registered = true;
                effect = new ID2D1Effect(context.CreateEffect(effectId));
            }
            catch (Exception failure)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup)
                {
                    var live = GetNativeForIsolation();
                    if (live.Length != 0)
                    {
                        NativeResourceIsolation.Retain(live);
                    }

                    throw new AggregateException(failure, cleanup);
                }
                throw;
            }
        }
        private ColorEncodingDrawing(ID2D1Effect effect, Registration registration, string key, bool inlineRecovery)
        {
            this.effect = effect;
            this.registration = registration;
            effectId = registration.EffectId;
            Key = key;
            GeneratesFinitePixels = inlineRecovery;
        }
        internal ComObject[] GetNativeForIsolation() => new ComObject?[] { effect, factory, registration?.Factory }.Where(p => p is { NativePointer: not 0 }).Cast<ComObject>().ToArray();
        internal void ClearInput() => Effect.SetInput(0, null, true);
        internal void IsolateRegistration() => registration?.Isolate();
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            if (registration is not null)
            {
                registration.CheckThread();
                BeforeSharedEffectDisposeForTests?.Invoke();
            }
            effect?.Dispose();
            effect = null;
            if (registered)
            {
                factory!.UnregisterEffect(effectId);
                registered = false;
            }
            factory?.Dispose();
            closed = true;
        }
        // エフェクトを破棄しただけでは、出力の解放や GPU 完了は確認できない。
        // このリースを返却できるのは、両方を確認した送信の処理だけ。
        internal void ReturnRegistration()
        {
            if (registration is null || returned)
            {
                return;
            }

            registration.CheckThread();
            if (!closed)
            {
                throw new InvalidOperationException("Preview effect is still live.");
            }

            returned = true;
            registration.ReturnSafe();
        }
        internal sealed class PreparedProgram
        {
            private readonly byte[] bytes;
            private readonly GpuEncodingProgram origin;
            private readonly ColorEncodingDirection direction;
            private readonly ColorEncodingNumericStorage storage;
            private readonly bool previewWorkingDecode;
            internal bool InlineRecovery
            {
                get;
            }
            // ピクセルシェーダーと関数ライブラリは、Vortice の既定値を確認したこのフラグでコンパイルする。
            // バイト列には、キーやハッシュの代わりにコンパイル済みの二つの部分を格納する。
            private const int ShaderFlags = 0, EffectFlags = 0;
            internal PreparedProgram(GpuEncodingProgram program, ColorEncodingDirection direction, bool inlineRecovery, ColorEncodingNumericStorage storage)
                : this(program, direction, inlineRecovery, storage, previewWorkingDecode: false) { }
            private PreparedProgram(GpuEncodingProgram program, ColorEncodingDirection direction, bool inlineRecovery,
                ColorEncodingNumericStorage storage, bool previewWorkingDecode)
            {
                origin = program;
                this.direction = direction;
                this.storage = storage;
                InlineRecovery = inlineRecovery;
                this.previewWorkingDecode = previewWorkingDecode;
                var source = previewWorkingDecode
                    ? ColorEncodingGpuProgramBuilder.BuildPreviewWorkingDecodeStage(program)
                    : ColorEncodingGpuProgramBuilder.BuildOrdinaryPixelStage(program, direction, inlineRecovery, storage);
                bytes = EncodingShaderCompiler.PrepareDrawingSource(source, inlineRecovery).ToArray();
            }
            internal static PreparedProgram ForPreviewWorkingDecode(ColorEncodingPlan plan)
                => new(GpuEncodingProgram.GeneratePreviewWorkingDecode(plan), ColorEncodingDirection.Decode, inlineRecovery: true,
                    ColorEncodingNumericStorage.Rgb32, previewWorkingDecode: true);
            internal bool Matches(GpuEncodingProgram program, ColorEncodingDirection selected, bool recovery, ColorEncodingNumericStorage policy)
                => !previewWorkingDecode && ReferenceEquals(origin, program) && direction == selected && InlineRecovery == recovery && storage == policy;
            // ネイティブのインスタンスと登録は独立させ、変更不可のバイト列だけを共有する。
            internal ColorEncodingDrawing CreateDrawing(ID2D1DeviceContext context, string key) => new(context, key, bytes, InlineRecovery);
            internal bool SameAs(PreparedProgram other) => ReferenceEquals(this, other) || direction == other.direction && storage == other.storage && InlineRecovery == other.InlineRecovery
                && CompilerFlags == (other.CompilerFlags) && bytes.AsSpan().SequenceEqual(other.bytes);
            private (int Shader, int Effect) CompilerFlags => (ShaderFlags, EffectFlags);
            internal Registration Register(ID2D1DeviceContext context, ExecutionContextStamp stamp, bool workerNeutral = false) => new(context, stamp, this, bytes, workerNeutral);
        }
        // 対象の所有者ごとに現在の登録を保持する。返却済みインスタンスは古い登録を直接参照し、
        // ファクトリー全体でのプログラム登録は設けない。
        internal sealed class Registration
        {
            internal readonly ID2D1Factory1 Factory;
            internal readonly Guid EffectId = Guid.NewGuid();
            private readonly PreparedProgram program;
            private readonly nint context;
            private readonly ExecutionContextStamp stamp;
            private readonly int thread = Environment.CurrentManagedThreadId;
            private readonly object gate = new();
            private readonly bool workerNeutral;
            private int instances;
            private bool lending = true, registered, disposed, faulted, isolated;
            internal int InstancesForTests
            {
                get
                {
                    lock (gate)
                    {
                        return instances;
                    }
                }
            }
            internal bool RegisteredForTests
            {
                get
                {
                    lock (gate)
                    {
                        return registered;
                    }
                }
            }
            internal Registration(ID2D1DeviceContext dc, ExecutionContextStamp stamp, PreparedProgram program, byte[] bytes, bool workerNeutral)
            {
                if (!stamp.IsValid)
                {
                    throw new ArgumentException("A live execution stamp is required.", nameof(stamp));
                }

                context = dc.NativePointer;
                this.stamp = stamp;
                this.program = program;
                this.workerNeutral = workerNeutral;
                using var raw = dc.Factory;
                Factory = raw.QueryInterface<ID2D1Factory1>();
                var shaderId = Guid.NewGuid();
                try
                {
                    Factory.RegisterEffect(() => new Implementation(bytes, shaderId), EffectId);
                    registered = true;
                }
                catch (Exception primary) { try { Factory.Dispose(); } catch (Exception cleanup) { RetainFactory(); throw new AggregateException(primary, cleanup); } throw; }
            }
            internal bool Matches(ID2D1DeviceContext dc, ExecutionContextStamp value, PreparedProgram candidate)
            {
                CheckThread();
                lock (gate)
                {
                    if (!lending || faulted || disposed || context != dc.NativePointer || stamp != value || !program.SameAs(candidate))
                    {
                        return false;
                    }
                }
                // ネイティブ D2D の呼び出しは登録状態のロックの外で行う。ネイティブ入力の後片付けで
                // 同じ登録の別インスタンスが返却される場合があるため。
                using var raw = dc.Factory;
                using var actual = raw.QueryInterface<ID2D1Factory1>();
                lock (gate)
                {
                    return lending && !faulted && !disposed && Factory.NativePointer == actual.NativePointer;
                }
            }
            internal ColorEncodingDrawing Lend(ID2D1DeviceContext dc, string key)
            {
                CheckThread();
                lock (gate)
                {
                    if (!lending || faulted || disposed || dc.NativePointer != context)
                    {
                        throw new InvalidOperationException("Drawing registration is closed or belongs to another context.");
                    }

                    instances++; // 処理中のネイティブ生成も数える。Close はこの時点で登録を解除できない。
                }
                try
                {
                    BeforeSharedEffectCreateForTests?.Invoke();
                    var instance = new ID2D1Effect(dc.CreateEffect(EffectId));
                    return new(instance, this, key, program.InlineRecovery);
                }
                catch (Exception failure)
                {
                    try
                    {
                        ReturnSafe();
                    }
                    catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                    throw;
                }
            }
            internal void Close()
            {
                CheckThread();
                bool release;
                lock (gate)
                {
                    lending = false;
                    release = ClaimRelease();
                }
                if (release)
                {
                    ReleaseNative();
                }
            }
            internal void Isolate()
            {
                CheckThread();
                bool retain = false, release = false;
                lock (gate)
                {
                    lending = false;
                    if (instances != 0)
                    {
                        if (!isolated)
                        {
                            isolated = true;
                            retain = true;
                        }
                    }
                    else
                    {
                        release = ClaimRelease();
                    }
                }
                if (retain)
                {
                    RetainFactory();
                }

                if (release)
                {
                    ReleaseNative();
                }
            }
            internal void ReturnSafe()
            {
                CheckThread();
                bool release;
                lock (gate)
                {
                    if (instances <= 0)
                    {
                        throw new InvalidOperationException("Drawing registration returned twice.");
                    }

                    instances--;
                    release = ClaimRelease();
                }
                if (release)
                {
                    ReleaseNative();
                }
            }
            // ゲートの中で呼ぶ。後片付けの権限を取得した呼び出し元だけがネイティブ資源を解体する。
            private bool ClaimRelease()
            {
                if (lending || instances != 0 || disposed || faulted || isolated)
                {
                    return false;
                }

                disposed = true;
                return true;
            }
            private void ReleaseNative()
            {
                try
                {
                    if (registered)
                    {
                        BeforeUnregisterForTests?.Invoke();
                        Factory.UnregisterEffect(EffectId);
                        lock (gate)
                        {
                            registered = false;
                        }
                    }
                    Factory.Dispose();
                }
                catch { lock (gate) { faulted = true; } RetainFactory(); throw; }
            }
            private void RetainFactory()
            {
                if (Factory.NativePointer != 0)
                {
                    NativeResourceIsolation.Retain([Factory]);
                }
            }
            internal void CheckThread()
            {
                if (!workerNeutral && thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Preview registration owner thread changed.");
                }
            }
        }
        [CustomEffect(1)]
        private sealed class Implementation(byte[] bytes, Guid shaderId) : CustomEffectBase, ID2D1DrawTransform
        {
            public override void Initialize(ID2D1EffectContext context, ID2D1TransformGraph graph)
            {
                context.LoadPixelShader(shaderId, bytes, bytes.Length);
                graph.SetSingleTransformNode(this);
            }
            public override void PrepareForRender(ChangeType changeType)
            {
            }
            public override void SetGraph(ID2D1TransformGraph graph) => graph.SetSingleTransformNode(this);
            public int GetInputCount() => 1;
            public void SetDrawInfo(ID2D1DrawInfo information)
            {
                information.SetPixelShader(shaderId, PixelOptions.None);
                information.SetInputDescription(0, new InputDescription { Filter = Vortice.Direct2D1.Filter.MinMagMipPoint, LevelOfDetailCount = 1 });
                information.SetOutputBuffer(BufferPrecision.PerChannel32Float, ChannelDepth.Four);
            }
            public void MapOutputRectToInputRects(RawRect outputRect, RawRect[] inputRects) => inputRects[0] = outputRect;
            public void MapInputRectsToOutputRect(RawRect[] inputRects, RawRect[] inputOpaqueSubRects, out RawRect outputRect, out RawRect outputOpaqueSubRect)
            {
                outputRect = inputRects[0];
                outputOpaqueSubRect = default;
            }
            public RawRect MapInvalidRect(int inputIndex, RawRect invalidInputRect) => invalidInputRect;
        }
    }
}

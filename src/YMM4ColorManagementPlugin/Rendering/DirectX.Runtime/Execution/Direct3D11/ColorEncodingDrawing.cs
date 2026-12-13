using System.Runtime.CompilerServices;
using System.Numerics;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;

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
        internal static Action? BeforeRegistrationFactoryQueryForTests;
        internal ColorEncodingDrawing(ID2D1DeviceContext context, GpuEncodingProgram program, ColorEncodingDirection direction, string key, bool inlineRecovery = false,
            ColorEncodingNumericStorage storagePolicy = ColorEncodingNumericStorage.Legacy16)
            : this(context, key, PreparedProgram.ForDrawing(program, direction, inlineRecovery, storagePolicy)) { }
        internal ColorEncodingDrawing(ID2D1DeviceContext context, GpuEncodingProgram program, ColorEncodingDirection direction, ColorEncodingExecutionKey key, bool inlineRecovery = false,
            ColorEncodingNumericStorage storagePolicy = ColorEncodingNumericStorage.Legacy16)
            : this(context, "", key.DrawingSource is { } source
                ? new PreparedProgram(source, inlineRecovery, direction, storagePolicy, key.Constants.ToArray(), key.Curves)
                : PreparedProgram.ForDrawing(program, direction, inlineRecovery, storagePolicy))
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
            : this(context, key, new PreparedProgram(stage, inlineRecovery)) { }
        private ColorEncodingDrawing(ID2D1DeviceContext context, string key, PreparedProgram prepared)
        {
            Key = key;
            GeneratesFinitePixels = prepared.InlineRecovery;
            using var raw = context.Factory;
            factory = raw.QueryInterface<ID2D1Factory1>();
            try
            {
                prepared.RegisterEffect(factory, effectId, null);
                registered = true;
                effect = new ID2D1Effect(context.CreateEffect(effectId));
                prepared.Bind(effect);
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
                throw new InvalidOperationException("Drawing effect is still live.");
            }

            returned = true;
            registration.ReturnSafe();
        }
        // 入力を接続する前に失敗した描画は GPU の完了待ちを必要としない。
        internal void DiscardUnsubmitted(Exception failure)
        {
            try
            {
                Dispose();
                ReturnRegistration();
            }
            catch (Exception cleanup)
            {
                IsolateRegistration();
                var live = GetNativeForIsolation();
                if (live.Length != 0)
                {
                    NativeResourceIsolation.Retain(live);
                }
                throw new AggregateException(failure, cleanup);
            }
        }

        internal sealed class PreparedProgram
        {
            // 直接描画と登録経由で同じ不変の準備結果を使う。元のプログラムやネイティブ資源は保持しない。
            private static readonly ConditionalWeakTable<GpuEncodingProgram, PreparedProgram> working = new();
            private readonly byte[] bytes;
            private readonly Vector4[] constants;
            private readonly ColorEncodingDirection direction;
            private readonly ColorEncodingNumericStorage storage;
            private readonly FixedGraphCurves.Tables? sampled;
            internal Guid ShaderId { get; }
            internal bool InlineRecovery { get; }
            internal bool IsGraph { get; }

            internal PreparedProgram(string source, bool inlineRecovery,
                ColorEncodingDirection direction = ColorEncodingDirection.Encode, ColorEncodingNumericStorage storage = ColorEncodingNumericStorage.Rgb32,
                Vector4[]? constants = null, FixedGraphCurves.Tables? sampled = null)
            {
                var compiled = EncodingShaderCompiler.PrepareDrawingShader(source, inlineRecovery);
                bytes = compiled.DrawingBytes;
                ShaderId = compiled.ShaderId;
                InlineRecovery = inlineRecovery;
                this.direction = direction;
                this.storage = storage;
                this.constants = constants ?? [];
                this.sampled = sampled;
            }

            private PreparedProgram(byte[] graphBytecode)
            {
                bytes = graphBytecode;
                ShaderId = Guid.NewGuid();
                IsGraph = true;
                direction = ColorEncodingDirection.Encode;
                storage = ColorEncodingNumericStorage.Rgb32;
                InlineRecovery = true;
                constants = [];
            }

            internal static PreparedProgram ForFixedGraphTransform(byte[] graphBytecode) => new(graphBytecode);

            internal static PreparedProgram ForDrawing(GpuEncodingProgram program, ColorEncodingDirection direction,
                bool inlineRecovery, ColorEncodingNumericStorage storage)
                => inlineRecovery && direction == ColorEncodingDirection.Encode && storage == ColorEncodingNumericStorage.Rgb32
                    ? ForWorking(program)
                    : new(ColorEncodingGpuProgramBuilder.BuildOrdinaryPixelStage(program, direction, inlineRecovery, storage), inlineRecovery, direction, storage);

            internal static PreparedProgram ForWorking(GpuEncodingProgram program)
                => working.GetValue(program, static p => WorkingTransfer.CanConvert(p)
                    ? Prepare(WorkingTransfer.ForConversion(p), ColorEncodingDirection.Encode)
                    : new(ColorEncodingGpuProgramBuilder.BuildOrdinaryPixelStage(p, ColorEncodingDirection.Encode, true, ColorEncodingNumericStorage.Rgb32), true));

            internal static PreparedProgram ForLinearDecode(ColorEncodingPlan plan)
                => Prepare(WorkingTransfer.ForLinearDecode(plan), ColorEncodingDirection.Decode);
            private static PreparedProgram Prepare(WorkingTransfer transfer, ColorEncodingDirection direction)
                => new(transfer.PixelSource, true, direction, ColorEncodingNumericStorage.Rgb32, transfer.Constants, transfer.Curves);

            internal void RegisterEffect(ID2D1Factory1 factory, Guid id, FixedGraphCurves? curves)
            {
                if (IsGraph || constants.Length != 0 || sampled is not null)
                {
                    factory.RegisterEffect(() => new GraphImplementation(bytes, ShaderId, curves, sampled), id);
                }
                else
                {
                    factory.RegisterEffect(() => new Implementation(bytes, ShaderId), id);
                }
            }

            // 登録を共有していても係数は今回生成したエフェクトだけに設定する。
            internal void Bind(ID2D1Effect effect)
            {
                for (int index = 0; index < constants.Length; index++)
                {
                    // 新規インスタンスの定数バッファーはゼロ初期化されている。
                    if (constants[index] != Vector4.Zero)
                    {
                        effect.SetValue(index, constants[index]);
                    }
                }
            }

            internal ColorEncodingDrawing CreateDrawing(ID2D1DeviceContext context, string key, Registration? registration = null)
            {
                if (registration is null)
                {
                    return new(context, key, this);
                }

                var drawing = registration.Lend(context, key);
                try
                {
                    Bind(drawing.Effect);
                    return drawing;
                }
                catch (Exception failure)
                {
                    drawing.DiscardUnsubmitted(failure);
                    throw;
                }
            }

            internal bool SameAs(PreparedProgram other) => ReferenceEquals(this, other)
                || IsGraph == other.IsGraph && direction == other.direction && storage == other.storage
                && InlineRecovery == other.InlineRecovery && constants.Length == other.constants.Length
                && sampled == other.sampled && (ShaderId == other.ShaderId || bytes.AsSpan().SequenceEqual(other.bytes));
            internal Registration Register(ID2D1DeviceContext context, ExecutionContextStamp stamp, bool workerNeutral = false)
                => new(context, stamp, this, workerNeutral);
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
            internal FixedGraphCurves? GraphCurves { get; }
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
            internal Registration(ID2D1DeviceContext dc, ExecutionContextStamp stamp, PreparedProgram program, bool workerNeutral)
            {
                if (!stamp.IsValid)
                {
                    throw new ArgumentException("A live execution stamp is required.", nameof(stamp));
                }

                context = dc.NativePointer;
                this.stamp = stamp;
                this.program = program;
                this.workerNeutral = workerNeutral;
                Factory = QueryFactory(dc);
                try
                {
                    GraphCurves = program.IsGraph ? new() : null;
                    program.RegisterEffect(Factory, EffectId, GraphCurves);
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
                using var actual = QueryFactory(dc);
                lock (gate)
                {
                    return lending && !faulted && !disposed && Factory.NativePointer == actual.NativePointer;
                }
            }
            private static ID2D1Factory1 QueryFactory(ID2D1DeviceContext context)
            {
                BeforeRegistrationFactoryQueryForTests?.Invoke();
                using var factory = context.Factory;
                return factory.QueryInterface<ID2D1Factory1>();
            }

            // 同じデバイス世代が保持している描画コンテキストでは、生成時に照合した Factory を使う。
            // 入力が変わる場合も、新しいエフェクトの貸出と入力通知は通常どおり行う。
            internal bool MatchesKnownContext(ID2D1DeviceContext dc, ExecutionContextStamp value, PreparedProgram candidate)
            {
                CheckThread();
                lock (gate)
                {
                    return lending && registered && !faulted && !disposed && Factory.NativePointer != 0
                        && context != 0 && context == dc.NativePointer && stamp == value && program.SameAs(candidate);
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
                    throw new InvalidOperationException("Drawing registration owner thread changed.");
                }
            }
        }
        [CustomEffect(1)]
        private class Implementation(byte[] bytes, Guid shaderId) : CustomEffectBase, ID2D1DrawTransform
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
            public virtual void SetDrawInfo(ID2D1DrawInfo information)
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

        [CustomEffect(1)]
        private sealed class GraphImplementation(byte[] bytes, Guid shaderId, FixedGraphCurves? curves, FixedGraphCurves.Tables? sampled) : Implementation(bytes, shaderId)
        {
            private const int SourceCurveTextureSlot = 1;
            private const int ToneTextureSlot = 2;
            private const int TargetCurveTextureSlot = 3;
            private static readonly Guid hlgResourceId = new("092fb111-63c1-46b6-a8bc-0f501976da99");
            private static readonly Guid pqResourceId = new("96434c1a-44cf-4a39-82e9-e542ebefd752");
            private static readonly Guid emptyToneResourceId = new("577461fc-3123-43cd-81cd-589e3de5b959");
            private static readonly Guid emptyCurveResourceId = new("05456c02-2367-4dc9-92b9-a16fce61fddd");
            private static readonly byte[] emptyToneTexel = new byte[8];
            private static readonly byte[] emptyCurveTexel = new byte[16];
            private ID2D1EffectContext? effectContext;
            private ID2D1DrawInfo? drawInformation;
            private Buffer constants;
            private float uploadedLut;
            private FixedGraphCurveTable? sourceCurve, targetCurve;
            private bool curvesBound;

            private struct Buffer
            {
                internal Vector4 Source0, Source1, Source2, Source3;
                internal Vector4 Target0, Target1, Target2, Target3;
                internal Vector4 LutValues;
                internal Vector4 Back0, Back1, Back2;
                internal Vector4 Tone0, Tone1, Gamut0, Gamut1;
                internal Vector4 Selectors, CurveCounts;
                internal MappingRow TargetParts0, TargetParts1, TargetParts2;
                internal MappingRow BackParts0, BackParts1, BackParts2;
            }

            // b0 の末尾に各行を float4 2 本で置く。符号化と例外値の処理には元の係数も残す。
            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 32)]
            private readonly struct MappingRow(Vector4 row)
            {
                internal readonly Vector2 Red = Split(row.X);
                internal readonly Vector2 Green = Split(row.Y);
                internal readonly Vector2 Blue = Split(row.Z);

                // Graph_SignedParts と同じ表現にする。非正規数は浮動小数点演算を通さず正規化する。
                private static Vector2 Split(float value)
                {
                    var bits = BitConverter.SingleToUInt32Bits(value);
                    var magnitude = bits & 0x7fffffffu;
                    if (magnitude == 0)
                    {
                        return new(value, 0);
                    }

                    var exponent = (int)(magnitude >> 23) - 127;
                    if (exponent == -127)
                    {
                        var shift = 23 - BitOperations.Log2(magnitude);
                        magnitude <<= shift;
                        exponent = -126 - shift;
                    }

                    var mantissa = (bits & 0x80000000u) | 0x3f800000u | (magnitude & 0x7fffffu);
                    return new(BitConverter.UInt32BitsToSingle(mantissa), exponent);
                }
            }

            [CustomEffectProperty(PropertyType.Vector4, 0)]
            public Vector4 Source0 { get => constants.Source0; set => constants.Source0 = value; }
            [CustomEffectProperty(PropertyType.Vector4, 1)]
            public Vector4 Source1 { get => constants.Source1; set => constants.Source1 = value; }
            [CustomEffectProperty(PropertyType.Vector4, 2)]
            public Vector4 Source2 { get => constants.Source2; set => constants.Source2 = value; }
            [CustomEffectProperty(PropertyType.Vector4, 3)]
            public Vector4 Source3 { get => constants.Source3; set => constants.Source3 = value; }
            [CustomEffectProperty(PropertyType.Vector4, 4)]
            public Vector4 Target0
            {
                get => constants.Target0;
                set
                {
                    constants.Target0 = value;
                    constants.TargetParts0 = new(value);
                }
            }
            [CustomEffectProperty(PropertyType.Vector4, 5)]
            public Vector4 Target1
            {
                get => constants.Target1;
                set
                {
                    constants.Target1 = value;
                    constants.TargetParts1 = new(value);
                }
            }
            [CustomEffectProperty(PropertyType.Vector4, 6)]
            public Vector4 Target2
            {
                get => constants.Target2;
                set
                {
                    constants.Target2 = value;
                    constants.TargetParts2 = new(value);
                }
            }
            [CustomEffectProperty(PropertyType.Vector4, 7)]
            public Vector4 Target3 { get => constants.Target3; set => constants.Target3 = value; }

            // XY は 100 nit 単位の上限と配置白、Z は 3D テーブルの辺長、W は HLG/PQ の選択。
            [CustomEffectProperty(PropertyType.Vector4, 8)]
            public Vector4 LutValues { get => constants.LutValues; set => constants.LutValues = value; }
            [CustomEffectProperty(PropertyType.Vector4, 9)]
            public Vector4 Back0
            {
                get => constants.Back0;
                set
                {
                    constants.Back0 = value;
                    constants.BackParts0 = new(value);
                }
            }
            [CustomEffectProperty(PropertyType.Vector4, 10)]
            public Vector4 Back1
            {
                get => constants.Back1;
                set
                {
                    constants.Back1 = value;
                    constants.BackParts1 = new(value);
                }
            }
            [CustomEffectProperty(PropertyType.Vector4, 11)]
            public Vector4 Back2
            {
                get => constants.Back2;
                set
                {
                    constants.Back2 = value;
                    constants.BackParts2 = new(value);
                }
            }
            [CustomEffectProperty(PropertyType.Vector4, 12)]
            public Vector4 Tone0 { get => constants.Tone0; set => constants.Tone0 = value; }
            [CustomEffectProperty(PropertyType.Vector4, 13)]
            public Vector4 Tone1 { get => constants.Tone1; set => constants.Tone1 = value; }
            [CustomEffectProperty(PropertyType.Vector4, 14)]
            public Vector4 Gamut0 { get => constants.Gamut0; set => constants.Gamut0 = value; }
            [CustomEffectProperty(PropertyType.Vector4, 15)]
            public Vector4 Gamut1 { get => constants.Gamut1; set => constants.Gamut1 = value; }
            [CustomEffectProperty(PropertyType.Vector4, 16)]
            public Vector4 Selectors { get => constants.Selectors; set => constants.Selectors = value; }
            [CustomEffectProperty(PropertyType.Vector4, 17)]
            public Vector4 CurveCounts { get => constants.CurveCounts; set => constants.CurveCounts = value; }

            public override void Initialize(ID2D1EffectContext context, ID2D1TransformGraph graph)
            {
                if (curves is not null || sampled is not null)
                {
                    effectContext = context.QueryInterface<ID2D1EffectContext>();
                }
                base.Initialize(context, graph);
            }

            public override void SetDrawInfo(ID2D1DrawInfo information)
            {
                base.SetDrawInfo(information);
                drawInformation = information;
                uploadedLut = -1;
                curvesBound = false;
            }

            public override void PrepareForRender(ChangeType changeType)
            {
                var information = drawInformation!;
                if ((curves?.Current ?? sampled) is { } tables)
                {
                    BindTextures(information, tables);
                }

                information.SetPixelShaderConstantBuffer(in constants);
            }

            private void BindTextures(ID2D1DrawInfo information, FixedGraphCurves.Tables tables)
            {
                if ((curves is not null || tables.Source is not null) && (!curvesBound || !ReferenceEquals(sourceCurve, tables.Source)))
                {
                    using var texture = CreateCurveTexture(effectContext!, tables.Source);
                    information.SetResourceTexture(SourceCurveTextureSlot, texture);
                    sourceCurve = tables.Source;
                }

                if ((curves is not null || tables.Target is not null) && (!curvesBound || !ReferenceEquals(targetCurve, tables.Target)))
                {
                    using var texture = CreateCurveTexture(effectContext!, tables.Target);
                    information.SetResourceTexture(TargetCurveTextureSlot, texture);
                    targetCurve = tables.Target;
                }

                if (curves is not null && LutValues.W != uploadedLut)
                {
                    using var texture = CreateToneTexture(effectContext!, LutValues.W);
                    information.SetResourceTexture(ToneTextureSlot, texture);
                    uploadedLut = LutValues.W;
                }

                curvesBound = true;
            }

            private static unsafe ID2D1ResourceTexture CreateToneTexture(ID2D1EffectContext context, float mode)
            {
                var hlg = mode == 1;
                var table = mode == 0 ? null : Ymm4CompatibilityToneLuts.Create(hlg ? "Ymm4Hlg" : "Ymm4Pq", outputWhiteNits: 100).Data;
                var resourceId = mode == 0 ? emptyToneResourceId : hlg ? hlgResourceId : pqResourceId;
                var size = table?.Size ?? 1;
                var texels = table?.BytesForResourceTexture ?? emptyToneTexel;
                int* extents = stackalloc int[] { size, size, size };
                ExtendMode* extend = stackalloc ExtendMode[] { ExtendMode.Clamp, ExtendMode.Clamp, ExtendMode.Clamp };
                var properties = new ResourceTextureProperties
                {
                    Extents = (nint)extents,
                    Dimensions = 3,
                    BufferPrecision = BufferPrecision.PerChannel16Float,
                    ChannelDepth = ChannelDepth.Four,
                    Filter = Filter.MinMagMipLinear,
                    ExtendModes = (nint)extend,
                };
                return context.CreateResourceTexture(resourceId, ref properties, texels, [size * 8, size * size * 8], texels.Length);
            }

            private static unsafe ID2D1ResourceTexture CreateCurveTexture(ID2D1EffectContext context, FixedGraphCurveTable? table)
            {
                var width = table?.Count ?? 1;
                var texels = table?.Texels ?? emptyCurveTexel;
                int* extents = stackalloc int[] { width, 1 };
                ExtendMode* extend = stackalloc ExtendMode[] { ExtendMode.Clamp, ExtendMode.Clamp };
                var properties = new ResourceTextureProperties
                {
                    Extents = (nint)extents,
                    Dimensions = 2,
                    BufferPrecision = BufferPrecision.PerChannel32Float,
                    ChannelDepth = ChannelDepth.Four,
                    Filter = Filter.MinMagMipPoint,
                    ExtendModes = (nint)extend,
                };
                return context.CreateResourceTexture(table is null ? emptyCurveResourceId : null, ref properties, texels, [width * 16], texels.Length);
            }

            protected override void DisposeCore(bool disposing)
            {
                effectContext?.Dispose();
                effectContext = null;
                base.DisposeCore(disposing);
            }
        }
    }
}

using System.Numerics;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;
using ColorMatrix = Vortice.Direct2D1.Effects.ColorMatrix;
using NativeColorManagement = Vortice.Direct2D1.Effects.ColorManagement;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>呼び出し元が評価区間を管理する、遅延グラフの色変換。</summary>
    internal sealed partial class DirectXColorTransformNode : IColorTransformNode, IColorDrawTransform
    {
        private readonly ColorGraphicsSession session;
        private readonly ID2D1DeviceContext context;
        private readonly ColorMatrix terminal;
        private readonly ID2D1Image output;
        private readonly bool requireTransformFeature;
        private readonly bool factoryAllowsWorkerMovement;
        private readonly object evaluationGate = new();
        private DpiCompensation? dpiCompensation;
        private Crop? dpiCrop;
        private ColorDpi? compensationDpi;
        private Vector4? dpiBounds;
        private NativeColorManagement? encodeIcc;
        private ColorEncodingDrawing? decodeIcc;
        private ID2D1ColorContext? iccBridge;
        private IccRgbProfile? encodeProfile;
        private (IccDecodeProgram Program, ExecutionContextStamp Context, AlphaMode Alpha)? decodeKey;
        private ColorEncodingDrawing.PreparedProgram? bytecode;
        private ColorEncodingDrawing.Registration? registration;
        private ColorEncodingDrawing? drawing;
        private readonly Vector4[] uploadedConstants = new Vector4[18];
        private NumericRequest? numericRequest;
        private double? mappedPeak;
        private nint drawInput;
        private long publicationRevision;
        private int brushUses;
        private bool published, disposed, drawingInBatch, disposeRequested;

        internal DirectXColorTransformNode(ColorGraphicsSession session, ID2D1DeviceContext context, bool requireTransformFeature)
        {
            this.session = session;
            this.context = context;
            this.requireTransformFeature = requireTransformFeature;
            using var factory = context.Factory;
            using var protection = factory.QueryInterfaceOrNull<ID2D1Multithread>();
            factoryAllowsWorkerMovement = protection?.MultithreadProtected == true;
            terminal = new ColorMatrix(context);
            try
            {
                // 通常は全域を通す。前段の構成が変わっても標準 Output の接続点を固定する。
                terminal.AlphaMode = ColorMatrixAlphaMode.Straight;
                terminal.SetValue((int)ColorMatrixProperties.ClampOutput, false);
                terminal.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                output = terminal.Output;
            }
            catch
            {
                terminal.Dispose();
                throw;
            }
        }

        public ID2D1Image Output
        {
            get
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!published)
                {
                    throw new InvalidOperationException("現在の色変換出力は発行されていません。");
                }

                var access = session.CheckGraphTransformAccess(factoryAllowsWorkerMovement, requireTransformFeature);
                if (access != ColorStatus.Success)
                {
                    throw new InvalidOperationException($"現在の色変換出力を参照できません ({access})。");
                }

                ColorBrushBinding.Current?.RetainTransform(session, this, drawInput, output.NativePointer);
                return output;
            }
        }

        public ColorResult<ColorImageInfo> Update(ID2D1Image input, in ColorGraphInfo info, ColorTransformPlan plan,
            ColorConversionConditions conditions = default)
        {
            lock (evaluationGate)
            {
                ObjectDisposedException.ThrowIf(disposed || disposeRequested, this);
                if (drawingInBatch || brushUses != 0)
                {
                    return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.Busy);
                }

                var revision = ++publicationRevision;
                var updated = UpdateOutput(input, in info, plan, conditions);
                if (updated.Status != ColorStatus.WrongThread)
                {
                    drawInput = updated.Status == ColorStatus.Success ? input.NativePointer : 0;
                }

                if (GraphTransformObservation.Current is { } observation && updated.TryGet(out var publishedInfo))
                {
                    observation.Record(this, revision, context.NativePointer, drawInput, output.NativePointer,
                        info, plan, conditions, publishedInfo);
                }
                return updated;
            }
        }

        internal bool HasPublication(long revision)
        {
            lock (evaluationGate)
            {
                return publicationRevision == revision && published && !disposeRequested && !disposed;
            }
        }

        private ColorResult<ColorImageInfo> UpdateOutput(ID2D1Image input, in ColorGraphInfo info, ColorTransformPlan plan,
            ColorConversionConditions conditions)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(plan);
            ColorStatus access;
            try
            {
                access = session.CheckGraphTransformAccess(factoryAllowsWorkerMovement, requireTransformFeature);
            }
            catch (ObjectDisposedException)
            {
                access = ColorStatus.Stopped;
            }

            if (access != ColorStatus.Success)
            {
                if (access != ColorStatus.WrongThread)
                {
                    published = false;
                }

                return ColorResult<ColorImageInfo>.FromStatus(access);
            }

            published = false;
            var image = info.ImageInfo;
            ColorResult<ColorImageInfo> result;
            try
            {
                result = UpdateGraph(input, image, plan, conditions);
            }
            catch (SharpGenException error)
            {
                result = ColorResult<ColorImageInfo>.FromStatus(ColorGraphicsSession.FromNativeError(error.HResult), error.Message);
            }
            catch (NotSupportedException error)
            {
                result = ColorResult<ColorImageInfo>.FromStatus(ColorStatus.Unsupported, error.Message);
            }
            catch (OutOfMemoryException error)
            {
                result = ColorResult<ColorImageInfo>.FromStatus(ColorStatus.ResourceLimit, error.Message);
            }
            finally
            {
                if (!published)
                {
                    DetachInputs();
                }
            }
            return result;
        }

        private ColorResult<ColorImageInfo> UpdateGraph(ID2D1Image input, ColorImageInfo info, ColorTransformPlan plan,
            ColorConversionConditions conditions)
        {
            if (input.NativePointer == 0 || input.NativePointer == output.NativePointer)
            {
                return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.InvalidPixels);
            }

            if (info.Alpha is not (AlphaMode.Premultiplied or AlphaMode.Opaque))
            {
                return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.Unsupported, "graph-drawable-alpha-required");
            }

            if (info.SourceDpi is { } dpi && (!float.IsFinite(dpi.X) || dpi.X <= 0 || !float.IsFinite(dpi.Y) || dpi.Y <= 0))
            {
                return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.InvalidPixels, "graph-dpi");
            }

            var source = plan.InterpretInputAs ?? info.Color;
            if (source is null)
            {
                return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.UnknownColor);
            }

            ArgumentNullException.ThrowIfNull(plan.Target);
            var mapping = plan.Mapping ?? ColorMapping.None;
            var inputPeak = plan.InterpretInputAs is null ? info.ToneOutputPeakNits : null;
            var referencePeak = plan.InterpretInputAs is null ? info.ReferencePeakNits : null;
            var origin = plan.InterpretInputAs is null ? info.Origin : ColorOrigin.Known;
            if (source == plan.Target && mapping == ColorMapping.None)
            {
                var compensated = ConnectOutput(input, info.SourceDpi, input);
                drawing?.ClearInput();
                ClearIccInputs();
                published = true;
                return ColorResult<ColorImageInfo>.Ok(info with
                {
                    Color = plan.Target,
                    Origin = origin,
                    Alpha = compensated ? AlphaMode.Premultiplied : info.Alpha,
                    ToneOutputPeakNits = inputPeak,
                    ReferencePeakNits = referencePeak,
                });
            }

            // 新しいトーン処理に前段の上限を重ねない。露出だけの場合にも古いピークは保証できない。
            if (mapping.Tone.OutputPeakNits is not null)
            {
                inputPeak = null;
                referencePeak = null;
            }

            if (mapping.Gamut.Kind != GamutMappingKind.None && conditions.GamutPeakNits is null && inputPeak is { } peak)
            {
                if (!double.IsFinite(peak) || peak < 0)
                {
                    return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.Unsupported, "graph-invalid-tone-peak");
                }

                conditions = new(conditions.SdrWhiteNits, peak);
            }

            var sourceIcc = source as IccRgbFrameColor;
            var targetIcc = plan.Target as IccRgbFrameColor;
            if (sourceIcc is { Profile.CanDecode: false } || targetIcc is { Profile.CanEncode: false })
            {
                return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.Unsupported, "icc-profile-direction");
            }

            var decodedProfile = sourceIcc is null ? null : IccDecodeProgram.Inspect(sourceIcc.Profile);
            if (decodedProfile is { Program: null })
            {
                return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.Unsupported, decodedProfile.Reason);
            }

            if (targetIcc is not null && !CanEncodeIcc(targetIcc.Profile))
            {
                return ColorResult<ColorImageInfo>.FromStatus(ColorStatus.Unsupported, "icc-profile-outside-verified-graph-range");
            }

            var from = sourceIcc is null ? NumericSpace(source) : DirectXIccGraph.LinearBt2020(sourceIcc.Luminance);
            var to = NumericSpace(plan.Target);
            var request = new NumericRequest(from, to, mapping, conditions, info.Alpha);
            var status = PrepareDrawing(request);
            if (status != ColorStatus.Success)
            {
                return ColorResult<ColorImageInfo>.FromStatus(status);
            }

            using var decoded = decodedProfile?.Program is { } program ? BindIccDecode(input, program, info.Alpha) : null;
            drawing!.Effect.SetInput(0, decoded ?? input, true);
            using var converted = drawing.Effect.Output;
            using var encoded = targetIcc is null ? null : BindIccEncode(converted, targetIcc.Profile);
            var compensatedOutput = ConnectOutput(input, info.SourceDpi, encoded ?? converted);
            if (sourceIcc is null)
            {
                decodeIcc?.ClearInput();
            }

            if (targetIcc is null)
            {
                encodeIcc?.SetInput(0, null, true);
            }

            published = true;
            return ColorResult<ColorImageInfo>.Ok(new(plan.Target, origin,
                compensatedOutput ? AlphaMode.Premultiplied : info.Alpha,
                DrawPrecision.Float32, info.SourceDpi, mappedPeak ?? inputPeak)
            {
                ReferencePeakNits = mappedPeak is null ? referencePeak : null,
            });
        }

        private ColorStatus PrepareDrawing(NumericRequest request)
        {
            var identity = session.GetOrCreateIdentity();
            if (request == numericRequest && registration!.MatchesKnownContext(context, identity.Stamp, bytecode!))
            {
                return ColorStatus.Success;
            }

            // 曲線の各区間を横一列に格納する。描画を公開する前にデバイスの上限を確認する。
            var segments = Math.Max(request.Source.Transfer.DecodeSamples.Count, request.Target.Transfer.DecodeSamples.Count) - 1;
            if (segments > 0 && segments > context.MaximumBitmapSize)
            {
                return ColorStatus.Unsupported;
            }

            var prepared = RgbConversionPreparation.TryCreate(request.Source, request.Target, request.Mapping, request.Conditions);
            if (!prepared.TryGet(out var preparation))
            {
                return prepared.Status;
            }

            var tone = preparation.CompatibilityTone switch
            {
                ToneMappingKind.Ymm4Hlg => Transforms.Ymm4CompatibilityToneLuts.Create("Ymm4Hlg", preparation.CompatibilityWhiteNits!.Value),
                ToneMappingKind.Ymm4Pq => Transforms.Ymm4CompatibilityToneLuts.Create("Ymm4Pq", preparation.CompatibilityWhiteNits!.Value),
                _ => null,
            };
            var candidate = FixedGraphShader.Program;
            if (registration is null || !registration.MatchesKnownContext(context, identity.Stamp, candidate))
            {
                DetachInputs();
                DropDrawing();
                var next = candidate.Register(context, identity.Stamp, workerNeutral: true);
                try
                {
                    drawing = next.Lend(context, "color-transform-node");
                }
                catch
                {
                    next.Close();
                    throw;
                }

                registration = next;
                bytecode = candidate;
            }

            numericRequest = null;
            var inputMatrix = preparation.InputSpace.RgbToCanonical.Values;
            var outputMatrix = preparation.OutputSpace.CanonicalToRgb.Values;
            var inputTransfer = request.Source.Transfer;
            var outputTransfer = request.Target.Transfer;
            SetEncodingConstants(0, preparation.InputSpace, inputMatrix, FixedGraphShader.GammaExponent(inputTransfer, inverse: false));
            SetEncodingConstants(4, preparation.OutputSpace, outputMatrix, FixedGraphShader.GammaExponent(outputTransfer, inverse: true));
            SetConstant(8, tone is null ? default : new Vector4(tone.Peak, tone.White, tone.Data.Size,
                preparation.CompatibilityTone == ToneMappingKind.Ymm4Hlg ? 1 : 2));
            SetMappingConstants(preparation);
            SetConstant(16, FixedGraphShader.Selectors(preparation, inputTransfer, inputMatrix, outputTransfer, outputMatrix, request.Alpha));
            SetConstant(17, registration!.GraphCurves!.Update(inputTransfer, outputTransfer));

            numericRequest = request;
            mappedPeak = preparation.ToneOutputPeakNits ?? tone?.OutputWhiteNits * tone?.Data.MaximumRgb;
            return ColorStatus.Success;
        }

        private void SetEncodingConstants(int first, RgbConversionSpace encoding,
            IReadOnlyList<float> matrix, float gammaExponent)
        {
            var hlg = encoding.Hlg;
            SetConstant(first, new(matrix[0], matrix[1], matrix[2], encoding.ScaleTo100Nits));
            SetConstant(first + 1, new(matrix[3], matrix[4], matrix[5], hlg?.PeakNits ?? 0));
            SetConstant(first + 2, new(matrix[6], matrix[7], matrix[8], hlg?.SystemGamma ?? 0));
            SetConstant(first + 3, new(hlg?.RedLuma ?? 0, hlg?.GreenLuma ?? 0, hlg?.BlueLuma ?? 0, gammaExponent));
        }

        private void SetMappingConstants(RgbConversionPreparation preparation)
        {
            var back = preparation.OutputSpace.RgbToCanonical.Values;
            var forward = preparation.OutputSpace.CanonicalToRgb.Values;
            SetConstant(9, new(back[0], back[1], back[2], 0));
            SetConstant(10, new(back[3], back[4], back[5], 0));
            SetConstant(11, new(back[6], back[7], back[8], 0));

            var tone = preparation.Tone;
            var flags = (RgbMappingShaderSource.Identity(forward) ? 1 : 0) | (RgbMappingShaderSource.Identity(back) ? 2 : 0);
            SetConstant(12, new(tone?.Peak ?? 0, tone?.Output ?? 0, tone?.Knee ?? 0, tone?.Scale ?? 1));
            SetConstant(13, new(tone?.Coefficient ?? 0, tone?.ChannelMix ?? 0, tone?.Mode ?? 0, flags));
            var gamut = preparation.Gamut;
            SetConstant(14, new(gamut?.Mode ?? 0, gamut?.Start ?? 0, gamut?.Peak ?? 0, 0));
            SetConstant(15, new(gamut?.Weights ?? default, 0));
        }

        private void SetConstant(int index, Vector4 value)
        {
            if (uploadedConstants[index] != value)
            {
                drawing!.Effect.SetValue(index, value);
                uploadedConstants[index] = value;
            }
        }

        private bool ConnectOutput(ID2D1Image rawInput, ColorDpi? sourceDpi, ID2D1Image result)
        {
            if (sourceDpi is { } dpi && (dpi.X != 96 || dpi.Y != 96))
            {
                using var bitmap = rawInput.QueryInterfaceOrNull<ID2D1Bitmap>();
                if (bitmap is not null)
                {
                    dpiCompensation ??= CreateDpiCompensation();
                    if (compensationDpi != dpi)
                    {
                        dpiCompensation.SetValue((int)DpiCompensationProperties.InputDpi, new Vector2(dpi.X, dpi.Y));
                        compensationDpi = dpi;
                    }

                    // 点演算は元の画素格子で済ませてから、描画先の DPI に合わせて一度だけ補償する。
                    dpiCompensation.SetInput(0, result, true);
                    using var scaled = dpiCompensation.Output;
                    var size = bitmap.Size;
                    ConnectDpiBounds(scaled, new(0, 0, size.Width, size.Height));
                    return true;
                }
            }

            terminal.SetInput(0, result, true);
            dpiCrop?.SetInput(0, null, true);
            dpiCompensation?.SetInput(0, null, true);
            return false;
        }

        private DpiCompensation CreateDpiCompensation()
        {
            var effect = new DpiCompensation(context);
            try
            {
                effect.InterpolationMode = DpiCompensationInterpolationMode.NearestNeighbor;
                effect.BorderMode = BorderMode.Soft;
                effect.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                return effect;
            }
            catch
            {
                effect.Dispose();
                throw;
            }
        }

        private void ConnectDpiBounds(ID2D1Image input, Vector4 bounds)
        {
            dpiCrop ??= new Crop(context);
            if (dpiBounds != bounds)
            {
                // DPI 補償の矩形は描画先の画素境界に丸められる。端の被覆率は元の DIP 矩形で制限する。
                dpiCrop.BorderMode = BorderMode.Soft;
                dpiCrop.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                dpiCrop.Rectangle = bounds;
                dpiBounds = bounds;
            }

            dpiCrop.SetInput(0, input, true);
            using var clipped = dpiCrop.Output;
            terminal.SetInput(0, clipped, true);
        }

        public void ClearInput()
        {
            lock (evaluationGate)
            {
                ObjectDisposedException.ThrowIf(disposed || disposeRequested, this);
                if (drawingInBatch || brushUses != 0)
                {
                    throw new InvalidOperationException("色変換ノードを使用中の描画がまだ提出されていません。");
                }

                published = false;
                drawInput = 0;
                DetachInputs();
            }
        }

        ID2D1Image IColorDrawTransform.BorrowDrawOutput(ColorGraphicsSession drawSession, scoped ColorGraphView source)
        {
            lock (evaluationGate)
            {
                ObjectDisposedException.ThrowIf(disposed || disposeRequested, this);
                if (!ReferenceEquals(session, drawSession) || drawInput != source.BorrowedImage.NativePointer)
                {
                    throw new ArgumentException("このグラフと描画セッションで更新した色変換ノードが必要です。", nameof(source));
                }

                var image = Output;
                drawingInBatch = true;
                return image;
            }
        }

        void IColorDrawTransform.EndDrawUse(bool isolate)
        {
            lock (evaluationGate)
            {
                drawingInBatch = false;
                if (isolate)
                {
                    Isolate();
                }
                else if (disposeRequested && brushUses == 0)
                {
                    DisposeOutput();
                }
            }
        }

        internal void BeginBrushUse()
        {
            lock (evaluationGate)
            {
                ObjectDisposedException.ThrowIf(disposed || disposeRequested, this);
                brushUses = checked(brushUses + 1);
            }
        }

        internal void EndBrushUse()
        {
            lock (evaluationGate)
            {
                brushUses--;
                if (brushUses == 0 && !drawingInBatch && disposeRequested)
                {
                    DisposeOutput();
                }
            }
        }

        private void DetachInputs()
        {
            terminal.SetInput(0, null, true);
            dpiCrop?.SetInput(0, null, true);
            dpiCompensation?.SetInput(0, null, true);
            drawing?.ClearInput();
            ClearIccInputs();
        }

        private void DropDrawing()
        {
            var previous = drawing;
            var previousRegistration = registration;
            drawing = null;
            registration = null;
            bytecode = null;
            numericRequest = null;
            Array.Clear(uploadedConstants);
            try
            {
                previous?.Dispose();
                previous?.ReturnRegistration();
            }
            finally
            {
                previousRegistration?.Close();
            }
        }

        public void Dispose()
        {
            lock (evaluationGate)
            {
                disposeRequested = true;
                if (!drawingInBatch && brushUses == 0)
                {
                    DisposeOutput();
                }
            }
        }

        private void DisposeOutput()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            published = false;
            DetachInputs();
            output.Dispose();
            terminal.Dispose();
            dpiCrop?.Dispose();
            dpiCompensation?.Dispose();
            decodeIcc?.Dispose();
            encodeIcc?.Dispose();
            iccBridge?.Dispose();
            DropDrawing();
        }

        internal void Isolate()
        {
            if (disposed)
            {
                return;
            }

            // GPU 評価が退役したか不明なため、接続とシェーダーの登録を保持する。
            disposed = true;
            published = false;
            drawing?.IsolateRegistration();
            var native = new ComObject?[] { terminal, output, dpiCrop, dpiCompensation, encodeIcc, iccBridge }
                .OfType<ComObject>();
            NativeResourceIsolation.Retain(native.Concat(drawing?.GetNativeForIsolation() ?? [])
                .Concat(decodeIcc?.GetNativeForIsolation() ?? []));
        }

        private sealed record NumericRequest(ColorSpace Source, ColorSpace Target, ColorMapping Mapping,
            ColorConversionConditions Conditions, AlphaMode Alpha);
    }
}

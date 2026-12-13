using System.Diagnostics;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput
{
    internal sealed partial class StandardSrgbVideoFrame
    {
        // 更新はセッションの排他区間で実行する。公開面の保持と返却は読み取り側からも行われる。
        internal sealed partial class Worker(InputMemoryHost memory) : IDisposable
        {
            private static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(10);
            private readonly InputMemoryHost memoryHost = memory;
            private Generation? generation;
            private bool disposed;
            internal int WorkerCreationCount { get; private set; }
            internal int SurfaceCreationCount { get; private set; }
            internal int ShaderCreationCount { get; private set; }

            internal StandardSrgbVideoFrame Create(ID2D1DeviceContext context, RawVideoFrame raw,
                Action<Task> trackCleanup, bool forBitmapBrush, bool keepSourceColor)
            {
                var diagnostics = VideoInputRuntimeDiagnostics.IsEnabled;
                var start = diagnostics ? Stopwatch.GetTimestamp() : 0;
                var frame = Convert(context, raw, source: null, trackCleanup, forBitmapBrush, keepSourceColor, raw);
                if (diagnostics)
                {
                    VideoInputRuntimeDiagnostics.Write(new
                    {
                        kind = "video-input-standard-output",
                        processId = Environment.ProcessId,
                        elapsedTicks = Stopwatch.GetTimestamp() - start,
                        stopwatchFrequency = Stopwatch.Frequency,
                        width = raw.Width,
                        height = raw.Height,
                        outputFormat = frame.Bitmap.PixelFormat.Format.ToString(),
                        workerCreationCount = WorkerCreationCount,
                        surfaceCreationCount = SurfaceCreationCount,
                        shaderCreationCount = ShaderCreationCount,
                    });
                }

                return frame;
            }

            internal StandardSrgbVideoFrame QuantizeSourceRgb(ID2D1DeviceContext context, ID2D1Bitmap1 source,
                IDisposable sourceOwner, Action<Task> trackCleanup)
                => Convert(context, sourceOwner, source, trackCleanup, forBitmapBrush: false, keepSourceColor: false, raw: null);

            private StandardSrgbVideoFrame Convert(ID2D1DeviceContext context, IDisposable sourceOwner,
                ID2D1Bitmap1? source, Action<Task> trackCleanup, bool forBitmapBrush, bool keepSourceColor,
                RawVideoFrame? raw)
            {
                IDisposable? held = sourceOwner;
                try
                {
                    source ??= (ID2D1Bitmap1)raw!.Pixels;
                    using var surface = source.Surface;
                    using var input = surface.QueryInterface<ID3D11Texture2D>();
                    using var device = input.Device.QueryInterface<ID3D11Device>();
                    using var d2dDevice = context.Device;
                    if (keepSourceColor)
                    {
                        var completed = raw!.GetCompletedPixels();
                        using var d2dDevice2 = d2dDevice.QueryInterface<ID2D1Device2>();
                        using var dxgiDevice = d2dDevice2.DxgiDevice;
                        using var device1 = dxgiDevice.QueryInterface<ID3D11Device1>();
                        using var queue = device1.ImmediateContext;
                        if (completed.Bitmap == source.NativePointer.ToInt64() && completed.Device == device1.NativePointer.ToInt64()
                            && completed.Queue == queue.NativePointer.ToInt64())
                        {
                            var color = raw.Resolution.Effective ?? throw new InvalidOperationException("File video source color was not resolved.");
                            var publication = new StandardSrgbVideoFrame(raw, ((int)color.Primaries, (int)color.Transfer));
                            held = null;
                            return publication;
                        }
                    }

                    var current = AcquireGeneration(device, d2dDevice, source.PixelSize);
                    current.Submission.BeginExclusiveUse();
                    try
                    {
                        if (keepSourceColor)
                        {
                            var color = raw!.Resolution.Effective ?? throw new InvalidOperationException("File video source color was not resolved.");
                            return CopyRgb(current, source, input, ref held, SurfaceKind.OutputFloat, trackCleanup,
                                ((int)color.Primaries, (int)color.Transfer));
                        }

                        var converted = current.Rent(forBitmapBrush ? SurfaceKind.Brush : SurfaceKind.Rounded);
                        try
                        {
                            var program = forBitmapBrush ? Shader(raw!.Resolution.Effective!) : quantizationShader.Value;
                            // ブラシ用の色変換シェーダーは入力と変換後の異常を検証 UAV に記録する。
                            var validatePixels = forBitmapBrush;
                            using var view = device.CreateShaderResourceView(input);
                            var workspace = current.GetWorkspace(converted, program, validatePixels);
                            if (forBitmapBrush)
                            {
                                BeforeSrgbDispatchForTests?.Invoke(current.Submission);
                            }

                            var submittedOwner = held;
                            held = null;
                            D3D11ColorEncodingDispatch.Execute(current.Submission, current.Size.Width, current.Size.Height,
                                converted.Texture, program, [view], [input, view], CompletionTimeout, static _ => { },
                                reusable: workspace, physicalMemory: [converted.Memory], ownerLease: submittedOwner,
                                trackCleanup: trackCleanup, validatePixels: validatePixels, outputView: converted.OutputView);
                            if (forBitmapBrush)
                            {
                                // 同じ D2D デバイスのブラシは、BGRA8 に落とさずこの FP32 面を読む。
                                var result = new StandardSrgbVideoFrame(converted);
                                converted = null!;
                                return result;
                            }

                            return CopyRgb(current, converted.Bitmap, converted.Texture, ref held, SurfaceKind.OutputBgra,
                                trackCleanup, sourceMemory: converted.Memory);
                        }
                        finally { converted?.Release(); }
                    }
                    finally { current.Submission.EndExclusiveUse(); }
                }
                catch (Exception failure)
                {
                    // 完了が確認できない提出の資源は、完了監視が独立参照を保持する。
                    // この更新で使用した面と記録コンテキストは次の更新に戻さない。
                    try { RetireGeneration(); }
                    catch (Exception cleanup) { failure.Data["Standard video generation cleanup"] = cleanup; }
                    throw;
                }
                finally { held?.Dispose(); }
            }

            private Generation AcquireGeneration(ID3D11Device device, ID2D1Device drawingDevice, SizeI size)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (generation is not { } current || current.Device.NativePointer != device.NativePointer
                    || current.DrawingDevice != drawingDevice.NativePointer)
                {
                    RetireGeneration();
                    generation = current = new Generation(this, device, drawingDevice);
                    WorkerCreationCount++;
                }

                current.SetSize(size);
                return current;
            }

            private static StandardSrgbVideoFrame CopyRgb(Generation generation, ID2D1Bitmap1 source,
                ID3D11Texture2D input, ref IDisposable? sourceOwner, SurfaceKind kind, Action<Task> trackCleanup,
                (int Primaries, int Transfer) color = default, InputMemoryShare? sourceMemory = null)
            {
                var target = generation.Rent(kind);
                try
                {
                    var render = generation.Render;
                    using (var pending = new D3D11PendingCanonicalCompletion(generation.Submission.CompletionResources,
                        input, target.Texture))
                    {
                        trackCleanup(pending.Completion);
                        pending.RetainMemory([sourceMemory, target.Memory]);
                        if (sourceOwner is not null)
                        {
                            pending.RetainOwner(sourceOwner);
                            sourceOwner = null;
                        }

                        try
                        {
                            render.Target = target.Bitmap;
                            pending.Begin();
                            DrawCopy(render, source);
                            pending.SubmitMarker();
                            pending.Wait(CompletionTimeout, injectedFailure: null);
                        }
                        finally { render.Target = null; }
                    }

                    var result = new StandardSrgbVideoFrame(target, color);
                    target = null!;
                    return result;
                }
                finally { target?.Release(); }
            }

            private static void DrawCopy(ID2D1DeviceContext render, ID2D1Bitmap1 source)
            {
                render.BeginDraw();
                try
                {
                    render.DrawImage(source, InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                    BeforeEndDrawForTests?.Invoke(render);
                }
                catch (Exception primary)
                {
                    try { render.EndDraw().CheckError(); }
                    catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                    throw;
                }

                render.EndDraw().CheckError();
            }

            private void RetireGeneration()
            {
                var old = generation;
                generation = null;
                old?.Dispose();
            }

            public void Dispose()
            {
                disposed = true;
                RetireGeneration();
            }
        }
    }
}

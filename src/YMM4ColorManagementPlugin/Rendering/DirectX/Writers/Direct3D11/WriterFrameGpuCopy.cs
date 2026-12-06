using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using System.Diagnostics;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers.Direct3D11
{
    /// <summary>合意した画素形式へコピーする Writer 所有のスロットです。ホストの同期借用とは独立しています。
    /// ビューとデバイスは Dispose まで借用します。消費側の処理は直列化し、
    /// すべての GPU 作業を終えてから破棄します。CopyFrom はコピー自身の完了まで確認します。</summary>
    internal sealed class WriterFrameGpuCopy : IDisposable
    {
        private ID3D11Device? device;
        private ID3D11DeviceContext? context;
        private ID3D11Multithread? protection;
        private ID3D11Texture2D? texture;
        private ID3D11ShaderResourceView? view;
        private ID3D11Query? completion;
        private IResourceMemoryAllocation? memory;
        private readonly object gate = new();
        private readonly ExecutionContextStamp sourceContext;
        private readonly int width, height;
        private readonly ColorFrameInfo inputContract;
        private readonly Format inputFormat;
        private bool disposed, quarantined;
        private static readonly System.Collections.Concurrent.ConcurrentBag<WriterFrameGpuCopy> failedOwners = new();
        public ID3D11Device Device => !disposed && !quarantined ? device! : throw new ObjectDisposedException(nameof(WriterFrameGpuCopy));
        public ID3D11Texture2D Texture => !disposed && !quarantined ? texture! : throw new ObjectDisposedException(nameof(WriterFrameGpuCopy));
        public ID3D11ShaderResourceView ShaderView => !disposed && !quarantined ? view! : throw new ObjectDisposedException(nameof(WriterFrameGpuCopy));

        public WriterFrameGpuCopy(IColorFrame first) : this(first, null, allowProjectOutput: false)
        {
        }

        /// <summary>添付されたホストの予算で、作業色またはプロジェクト出力色の FP32 コピー先を確保します。</summary>
        public WriterFrameGpuCopy(IColorFrame first, VideoFileWriterColorContext writer)
            : this(first, writer ?? throw new ArgumentNullException(nameof(writer)), allowProjectOutput: true)
        {
        }

        private WriterFrameGpuCopy(IColorFrame first, VideoFileWriterColorContext? writer, bool allowProjectOutput)
        {
            ArgumentNullException.ThrowIfNull(first);
            var header = first.Info;
            if ((header.Stage != FrameStage.WorkingRgb && !(allowProjectOutput && header.Stage == FrameStage.RequestedRgb))
                || header.PixelFormat != PixelFormat.Rgba32Float || header.Precision != DrawPrecision.Float32)
            {
                throw new InvalidOperationException("Writer copy requires an agreed FP32 RGB frame.");
            }

            if (writer is not null && (header.Storage.Width != writer.Width || header.Storage.Height != writer.Height
                || header.Frame.Root.HostGeneration != writer.ProjectColor.Project.HostGeneration))
            {
                throw new InvalidOperationException("Writer copy frame differs from the attached host or size.");
            }

            inputContract = header;
            inputFormat = Format.R32G32B32A32_Float;
            sourceContext = header.Context;
            width = header.Storage.Width;
            height = header.Storage.Height;
            try
            {
                ValidateHeader(first.Info);
                DirectXWriterFrameAccess.Borrow(first, (bitmap, h) =>
                {
                    using var surface = bitmap.Surface;
                    using var source = surface.QueryInterface<ID3D11Texture2D>();
                    device = source.Device.QueryInterface<ID3D11Device1>();
                    if (device.NativePointer.ToInt64() != h.Context.DeviceId)
                    {
                        throw new InvalidOperationException("Writer GPU device differs from issued identity.");
                    }

                    context = device.ImmediateContext.QueryInterface<ID3D11DeviceContext>();
                    protection = context.QueryInterface<ID3D11Multithread>();
                    protection.SetMultithreadProtected(true);
                    if (writer is not null)
                    {
                        var endpoint = writer.ResourceMemory ?? throw new InvalidOperationException("Writer host memory is unavailable.");
                        var budget = DirectXResourceMemory.For(device, host: endpoint)
                            ?? throw new InvalidOperationException("Writer adapter memory is unavailable.");
                        memory = DirectXResourceMemory.Reserve(budget, checked((long)width * height * 16), 0, "writer-frame-gpu-copy");
                    }
                    texture = device.CreateTexture2D(new Texture2DDescription(inputFormat, width, height, mipLevels: 1, bindFlags: BindFlags.ShaderResource));
                    view = device.CreateShaderResourceView(texture);
                    completion = device.CreateQuery(QueryType.Event);
                    memory?.Commit();
                });
            }
            catch (Exception error)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
        }

        public void CopyFrom(IColorFrame frame, CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(frame);
            cancellation.ThrowIfCancellationRequested();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed || quarantined, this);
                ValidateHeader(frame.Info);
                DirectXWriterFrameAccess.BorrowWithRetirement(frame, (bitmap, header, abandon) =>
                {
                    using var surface = bitmap.Surface;
                    using var source = surface.QueryInterface<ID3D11Texture2D>();
                    using var actual = source.Device.QueryInterface<ID3D11Device1>();
                    var description = source.Description;
                    if (actual.NativePointer != device!.NativePointer || description.Format != inputFormat
                        || description.Width != width || description.Height != height || description.MipLevels != 1
                        || description.ArraySize != 1 || description.SampleDescription.Count != 1)
                    {
                        throw new InvalidOperationException("Writer copy requires matching same-device agreed storage.");
                    }

                    bool submitted = false, completed = false;
                    var guard = protection!;
                    guard.Enter();
                    try
                    {
                        cancellation.ThrowIfCancellationRequested();
                        submitted = true;
                        context!.CopyResource(texture!, source);
                        context.End(completion!);
                        context.Flush();
                        var clock = Stopwatch.StartNew();
                        while (!context.GetData(completion!, AsyncGetDataFlags.DoNotFlush, out int ready) || ready == 0)
                        {
                            if (device.DeviceRemovedReason.Failure)
                            {
                                throw new IOException("Writer copy device was removed.");
                            }

                            if (clock.Elapsed > TimeSpan.FromSeconds(10))
                            {
                                throw new TimeoutException("Writer copy did not complete.");
                            }
                            // すでに送信したコピーの完了を確認した後にキャンセルを通知する。
                            Thread.Yield();
                        }
                        completed = true;
                        cancellation.ThrowIfCancellationRequested();
                    }
                    catch (Exception primary)
                    {
                        if (submitted && !completed)
                        {
                            abandon();
                            quarantined = true;
                            try
                            {
                                memory?.Isolate();
                                NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject[] { texture!, view!, completion!, context!, device!, guard });
                                texture = null;
                                view = null;
                                completion = null;
                                context = null;
                                device = null;
                                protection = null;
                            }
                            catch (Exception isolation) { failedOwners.Add(this); throw new AggregateException(primary, isolation); }
                        }
                        throw;
                    }
                    finally { guard.Leave(); }
                });
            }
        }

        private void ValidateHeader(ColorFrameInfo h)
        {
            if (h.Context != sourceContext || h.Storage.Width != width || h.Storage.Height != height || h.Stage != inputContract.Stage ||
                h.PixelFormat != inputContract.PixelFormat || h.Precision != inputContract.Precision || !h.PixelEncoding.Equals(inputContract.PixelEncoding) || h.Encoding != inputContract.Encoding || h.RgbSemantics != inputContract.RgbSemantics)
            {
                throw new InvalidOperationException("Writer copy input contract changed.");
            }
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                if (quarantined)
                {
                    return;
                }

                var errors = new List<Exception>();
                foreach (var resource in new IDisposable?[] { completion, view, texture, protection, context, device })
                {
                    try
                    {
                        resource?.Dispose();
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                try
                {
                    if (errors.Count == 0)
                    {
                        memory?.Dispose();
                    }
                    else
                    {
                        memory?.Isolate();
                    }
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0)
                {
                    throw new AggregateException("Writer copy cleanup failed.", errors);
                }
            }
        }
    }
}

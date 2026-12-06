using YMM4ColorManagementPlugin.FileSource.WIC.Decoding;
using System.Diagnostics;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Wic;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.FileSource.WIC.Execution.Icc;
using YMM4ColorManagementPlugin.FileSource.WIC.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.WIC.Execution.Retirement;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;
using AlphaMode = YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts.AlphaMode;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Publication
{
    // カラーマネジメントの許可に依存せず、一回の同期取得を行い、実際の GPU キューの完了を確認する。
    internal static class StandardImageOutput
    {
        internal static Action? BeforeReturnForTests;
        internal static Action<string>? ProbeForTests;
        internal static bool CompletionUnknownForTests;
        internal static TimeSpan CompletionTimeoutForTests = TimeSpan.FromSeconds(10);
        internal static ID2D1Bitmap? Create(IGraphicsDevicesAndContext devices, string path, InputMemoryHost? capacityHost = null)
        {
            using var reader = new OriginalImageReader();
            OriginalImagePixels original;
            try
            {
                original = (OriginalImagePixels)reader.Acquire(path, CancellationToken.None, null);
            }
            catch (System.IO.FileNotFoundException) { return null; }
            catch (System.IO.DirectoryNotFoundException) { return null; }
            using (original)
            {
                var context = devices.DeviceContext;
                Direct2DOriginalImageConversion.RequireCapabilities(context);
                using var d2d = context.Device;
                using var modern = d2d.QueryInterface<ID2D1Device2>();
                using var dxgi = modern.DxgiDevice;
                ID3D11Device? d3d = null;
                ID3D11DeviceContext? queue = null;
                ID3D11Query? query = null;
                InputMemoryAllocation? final = null, temporary = null, workspace = null;
                var work = new Direct2DOriginalImageConversion();
                ID2D1Bitmap? bitmap = null;
                var failures = new List<Exception>();
                var host = capacityHost ?? new InputMemoryHost();
                var bytes = checked((long)original.Width * original.Height * 16);
                var icc = !original.Icc.IsEmpty;
                var unknown = false;
                try
                {
                    d3d = dxgi.QueryInterface<ID3D11Device>();
                    queue = d3d.ImmediateContext;
                    ProbeForTests?.Invoke("queue-acquired");
                    d3d.DeviceRemovedReason.CheckError();
                    var capacity = InputResourceMemory.For(d3d, host: host)!;
                    final = InputResourceMemory.Reserve(capacity, bytes / 4, 0, "wic-standard-output");
                    temporary = InputResourceMemory.Reserve(capacity, icc ? checked(bytes * 3) : bytes, 0, "wic-standard-intermediate");
                    workspace = host.CpuMemory.Reserve(checked(bytes * (icc ? 2 : 1) + (icc ? original.Icc.Length * 2L + 4L * 1024 * 1024 : 0)), "wic-standard-workspace");
                    query = d3d.CreateQuery(QueryType.Event);
                    final?.Commit();
                    temporary?.Commit();
                    workspace.Commit();
                    try
                    {
                        var data = new OriginalImageRenderData(original.Width, original.Height, Enum.Parse<ImageDeviceColorModel>(original.Model),
                            Enum.Parse<AlphaMode>(original.SampleAlpha), original.Icc.ToArray());
                        work.ExecuteAccepted(context, data, original.Samples, original.SeparateAlpha, CancellationToken.None, true);
                    }
                    catch (Exception error) { failures.Add(error); }
                    if (work.MayHaveSubmitted)
                    {
                        try
                        {
                            queue.End(query);
                            queue.Flush();
                            var timer = Stopwatch.StartNew();
                            while (CompletionUnknownForTests || !queue.GetData(query, out int done) || done == 0)
                            {
                                if (timer.Elapsed >= CompletionTimeoutForTests)
                                {
                                    throw new TimeoutException("wic-standard-gpu-completion-unknown");
                                }

                                Thread.Yield();
                            }
                        }
                        catch (Exception error)
                        {
                            unknown = true;
                            work.Isolate();
                            final?.Isolate();
                            temporary?.Isolate();
                            NativeResourceIsolation.Retain(new ComObject[] { query, queue, d3d });
                            query = null;
                            queue = null!;
                            d3d = null!;
                            failures.Add(error);
                        }
                    }
                    if (failures.Count == 0)
                    {
                        ProbeForTests?.Invoke("before-publication-health");
                        d3d!.DeviceRemovedReason.CheckError();
                        using var output = work.DetachOutput();
                        bitmap = output.QueryInterface<ID2D1Bitmap>();
                        // 作成したこのラッパーを YMM4 の BitmapResource に引き渡す。
                        _ = new BitmapMemoryLifetime(bitmap, final!);
                        final = null;
                        BeforeReturnForTests?.Invoke();
                    }
                }
                catch (Exception error) { failures.Add(error); }
                finally
                {
                    void Return(IDisposable? value)
                    {
                        try
                        {
                            value?.Dispose();
                        }
                        catch (Exception error) { failures.Add(error); }
                    }
                    try
                    {
                        work.Dispose();
                    }
                    catch (Exception error) { final?.Isolate(); temporary?.Isolate(); failures.Add(error); }
                    Return(query);
                    Return(queue);
                    Return(d3d);
                    Return(workspace);
                    Return(temporary);
                    Return(final);
                }
                if (failures.Count == 0)
                {
                    return bitmap!;
                }

                try
                {
                    bitmap?.Dispose();
                }
                catch (Exception error) { failures.Add(error); }
                if (failures.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
                }

                throw new AggregateException(unknown ? "wic-standard-completion-unknown" : "wic-standard-conversion-failed", failures);
            }
        }
        private sealed class BitmapMemoryLifetime
        {
            private InputMemoryAllocation? claim;
            internal BitmapMemoryLifetime(ID2D1Bitmap bitmap, InputMemoryAllocation claim)
            {
                this.claim = claim;
                bitmap.Disposed += Released;
            }
            private void Released(DisposeBase bitmap, bool disposing)
            {
                bitmap.Disposed -= Released;
                Interlocked.Exchange(ref claim, null)?.Dispose();
            }
        }
    }
}

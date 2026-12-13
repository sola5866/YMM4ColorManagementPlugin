using Microsoft.Win32.SafeHandles;
using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission
{
    internal sealed partial class D3D11PendingCanonicalCompletion
    {
        // 即時キューを使う復号コピー、変換ワーカー、共有ブリッジが同じ完了時系列を使う。
        // 退役待ちも参照を持つため、ワーカーが先に終了してもフェンスは有効。
        internal sealed class DeviceResources : IDisposable
        {
            private const int MaximumPendingCompletions = 64;
            private const int FastRetryPolls = 3;
            private static readonly Lock RegistryGate = new();
            private static readonly Dictionary<nint, DeviceResources> Queues = [];
            private static long sharedFenceOpens;

            private readonly Lock gate = new();
            private readonly Dictionary<DeviceResources, ID3D11Fence> sharedFences = [];
            private readonly HashSet<DeviceResources> sharingProducers = [];
            private readonly List<Func<bool>> retirements = [];
            private readonly ID3D11Fence? fence;
            private readonly ID3D11DeviceContext4? fenceContext;
            private readonly nint registryKey;
            private Timer? retirementTimer;
            private bool polling;
            private int fastPollsRemaining;
            private int pendingCompletions;
            private ulong fenceValue;
            private int references = 1;
            private bool disposed;

            internal ID3D11Device Device { get; } = null!;
            internal ID3D11DeviceContext Context { get; } = null!;
            internal ID3D11Multithread Protection { get; } = null!;
            internal bool SupportsFence => fence is not null;
            internal bool Released => Volatile.Read(ref references) == 0;
            internal static long SharedFenceOpens => Interlocked.Read(ref sharedFenceOpens);
            internal Func<bool>? IsDeviceRemovedForTests { get; set; }
            internal Func<bool>? DeferRetirementPollingForTests
            {
                get; set;
            }

            internal DeviceResources(ID3D11Device device, bool allowFenceForTests = true)
                : this(device, allowFenceForTests, 0) { }

            private DeviceResources(ID3D11Device device, bool allowFence, nint registryKey)
            {
                this.registryKey = registryKey;
                try
                {
                    Device = device.QueryInterface<ID3D11Device>();
                    Context = Device.ImmediateContext.QueryInterface<ID3D11DeviceContext>();
                    Protection = Context.QueryInterface<ID3D11Multithread>();
                    Protection.SetMultithreadProtected(true);
                    if (allowFence)
                    {
                        try
                        {
                            using var fenceDevice = Device.QueryInterface<ID3D11Device5>();
                            fenceContext = Context.QueryInterface<ID3D11DeviceContext4>();
                            fence = fenceDevice.CreateFence(0, FenceFlags.Shared);
                        }
                        catch (Exception error) when (error is not OutOfMemoryException && !Device.DeviceRemovedReason.Failure)
                        {
                            // フェンスを使えないデバイスでは従来のイベントクエリを使う。
                        }
                    }
                    Interlocked.Increment(ref deviceResourceSetsCreated);
                }
                catch (Exception original)
                {
                    try
                    {
                        ReleaseResources();
                    }
                    catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                    throw;
                }
            }

            internal static DeviceResources Rent(ID3D11Device device)
            {
                var queue = device.ImmediateContext.NativePointer;
                if (queue == 0)
                {
                    throw new InvalidOperationException("The D3D11 immediate queue is unavailable.");
                }

                lock (RegistryGate)
                {
                    if (Queues.TryGetValue(queue, out var existing))
                    {
                        return existing.Acquire();
                    }

                    var created = new DeviceResources(device, allowFence: true, queue);
                    Queues.Add(queue, created);
                    return created;
                }
            }

            internal DeviceResources Acquire()
            {
                lock (RegistryGate)
                {
                    ObjectDisposedException.ThrowIf(disposed || references == 0, this);
                    checked { references++; }
                    Interlocked.Increment(ref deviceResourceReuses);
                    return this;
                }
            }

            internal ID3D11Fence OpenOn(DeviceResources consumer)
            {
                lock (RegistryGate)
                {
                    if (sharedFences.TryGetValue(consumer, out var cached))
                    {
                        return cached;
                    }

                    if (fence is null)
                    {
                        throw new NotSupportedException("Cross-device publication requires a producer fence.");
                    }

                    using var receiver = consumer.Device.QueryInterface<ID3D11Device5>();
                    using var handle = new SafeFileHandle(
                        fence.CreateSharedHandle(null, string.Empty), ownsHandle: true);
                    var opened = receiver.OpenSharedFence(handle.DangerousGetHandle());
                    try
                    {
                        consumer.sharingProducers.Add(this);
                        sharedFences.Add(consumer, opened);
                        Interlocked.Increment(ref sharedFenceOpens);
                        return opened;
                    }
                    catch
                    {
                        consumer.sharingProducers.Remove(this);
                        opened.Dispose();
                        throw;
                    }
                }
            }

            // 呼び出し元が即時コンテキストを排他中に採番して Signal する。
            internal ulong LastSignalValue => fenceValue;

            internal ulong Signal()
            {
                if (fenceValue == ulong.MaxValue - 1)
                {
                    throw new InvalidOperationException("The D3D11 completion fence has exhausted its values.");
                }

                var value = ++fenceValue;
                fenceContext!.Signal(fence!, value);
                return value;
            }

            internal ulong CompletedValue => fence?.CompletedValue ?? 0;

            internal bool IsDeviceRemoved()
            {
                try
                {
                    return IsDeviceRemovedForTests?.Invoke() == true || Device.DeviceRemovedReason.Failure;
                }
                catch { return false; }
            }

            internal void ReserveCompletion()
            {
                lock (gate)
                {
                    if (pendingCompletions == MaximumPendingCompletions)
                    {
                        throw new InvalidOperationException("The D3D11 queue completion limit has been reached.");
                    }

                    pendingCompletions++;
                }
            }

            internal void ReturnCompletion()
            {
                lock (gate)
                {
                    pendingCompletions--;
                }
            }

            internal void TrackRetirement(Func<bool> tryRetire)
            {
                lock (gate)
                {
                    retirements.Add(tryRetire);
                    fastPollsRemaining = FastRetryPolls;
                    if (!polling)
                    {
                        polling = true;
                        retirementTimer ??= CreateRetirementTimer();
                        retirementTimer.Change(1, Timeout.Infinite);
                    }
                }
            }

            private Timer CreateRetirementTimer()
            {
                // キューの監視に、起動したフレームの診断 ID やホストの AsyncLocal を引き継がない。
                AsyncFlowControl? restoreFlow = ExecutionContext.IsFlowSuppressed()
                    ? null : ExecutionContext.SuppressFlow();
                try
                {
                    return new Timer(static state => ((DeviceResources)state!).PollRetirements(), this,
                        Timeout.Infinite, Timeout.Infinite);
                }
                finally
                {
                    restoreFlow?.Undo();
                }
            }

            private void PollRetirements()
            {
                Func<bool>[] snapshot;
                lock (gate)
                {
                    snapshot = DeferRetirementPollingForTests?.Invoke() == true ? [] : [.. retirements];
                }

                foreach (var tryRetire in snapshot)
                {
                    // 各項目は完了または安全なデバイス終了を確認した場合だけ追跡から外す。
                    if (tryRetire())
                    {
                        lock (gate)
                        {
                            retirements.Remove(tryRetire);
                        }
                    }
                }

                lock (gate)
                {
                    polling = retirements.Count != 0;
                    if (polling)
                    {
                        // 新しい提出は短い間隔で確認し、長引く完了待ちだけなら間隔を広げる。
                        var delay = fastPollsRemaining == 0 ? 8 : 1;
                        fastPollsRemaining = Math.Max(0, fastPollsRemaining - 1);
                        retirementTimer!.Change(delay, Timeout.Infinite);
                    }
                }
            }

            internal void Release()
            {
                List<ID3D11Fence>? openedFences = null;
                lock (RegistryGate)
                {
                    if (references <= 0)
                    {
                        throw new InvalidOperationException("GPU completion handle reference underflow.");
                    }

                    if (--references != 0)
                    {
                        return;
                    }

                    if (registryKey != 0)
                    {
                        Queues.Remove(registryKey);
                    }

                    // どちらかのキュー世代が終了すれば、古い受け手で開いたフェンスを返す。
                    foreach (var (consumer, opened) in sharedFences)
                    {
                        consumer.sharingProducers.Remove(this);
                        (openedFences ??= []).Add(opened);
                    }
                    sharedFences.Clear();
                    foreach (var producer in sharingProducers)
                    {
                        if (producer.sharedFences.Remove(this, out var opened))
                        {
                            (openedFences ??= []).Add(opened);
                        }
                    }
                    sharingProducers.Clear();
                }
                ReleaseResources(openedFences);
            }

            private void ReleaseResources(List<ID3D11Fence>? openedFences = null)
            {
                List<Exception>? errors = null;
                void Free(IDisposable? value)
                {
                    try { value?.Dispose(); }
                    catch (Exception error) { (errors ??= []).Add(error); }
                }

                Free(retirementTimer);
                if (openedFences is not null)
                {
                    foreach (var opened in openedFences)
                    {
                        Free(opened);
                    }
                }
                Free(fence);
                Free(fenceContext);
                Free(Protection);
                Free(Context);
                Free(Device);
                if (errors is not null)
                {
                    throw new AggregateException("GPU completion device cleanup failed.", errors);
                }
            }

            public void Dispose()
            {
                lock (RegistryGate)
                {
                    if (disposed)
                    {
                        return;
                    }

                    disposed = true;
                }
                Release();
            }
        }
    }
}

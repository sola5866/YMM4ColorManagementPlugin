using System.Runtime.CompilerServices;
using SharpGen.Runtime;
using System.Collections.Concurrent;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Memory
{
    internal interface IResourceMemoryAllocation : IDisposable
    {
        void Commit();
        void Isolate();
    }

    // セッションの容量を管理する。容量の確保とフレームを借用してアクセスする権限は別に扱う。
    internal sealed class WriterMemoryServices
    {
        private readonly Func<long, long, string, (Action Commit, Action Isolate, Action Dispose)> reserveGpu;
        private readonly Func<long, string, (Action Commit, Action Isolate, Action Dispose)> reserveCpu;
        private readonly Func<int, string, byte[]> allocateBytes;
        internal WriterMemoryServices(object[] callbacks)
        {
            if (callbacks.Length != 3)
            {
                throw new InvalidDataException("Writer memory contract shape differs.");
            }

            reserveGpu = (Func<long, long, string, (Action, Action, Action)>)callbacks[0];
            reserveCpu = (Func<long, string, (Action, Action, Action)>)callbacks[1];
            allocateBytes = (Func<int, string, byte[]>)callbacks[2];
        }
        internal IResourceMemoryAllocation Reserve(long local, long staging, string purpose) => new Lease(reserveGpu(local, staging, purpose));
        internal WriterMemoryServices Cpu => this;
        internal IResourceMemoryAllocation Reserve(long bytes, string purpose) => new Lease(reserveCpu(bytes, purpose));
        internal byte[] AllocateBytes(int length, string purpose) => allocateBytes(length, purpose);
        private sealed class Lease((Action Commit, Action Isolate, Action Dispose) callbacks) : IResourceMemoryAllocation
        {
            private int disposed;
            public void Commit() => callbacks.Commit();
            public void Isolate() => callbacks.Isolate();
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                {
                    callbacks.Dispose();
                }
            }
        }
        private static readonly ConditionalWeakTable<byte[], ArrayClaim> arrays = new();
        private sealed class ArrayClaim(IResourceMemoryAllocation claim)
        {
            ~ArrayClaim()
            {
                claim.Dispose();
            }
        }
        internal static WriterMemoryServices Standalone(ID3D11Device device)
        {
            ArgumentNullException.ThrowIfNull(device);
            var gate = new object();
            long gpuUsed = 0, cpuUsed = 0;
            (Action, Action, Action) Reserve(long bytes, bool gpu)
            {
                if (bytes < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(bytes));
                }

                lock (gate)
                {
                    if (gpu)
                    {
                        gpuUsed = checked(gpuUsed + bytes);
                    }
                    else
                    {
                        cpuUsed = checked(cpuUsed + bytes);
                    }
                }
                bool isolated = false, returned = false;
                return (() => { }, () => { lock (gate) { isolated = true; } }, () => { lock (gate) { if (returned || isolated) { return; } returned = true; if (gpu) { gpuUsed -= bytes; } else { cpuUsed -= bytes; } } }
                );
            }
            var gpu = (Func<long, long, string, (Action, Action, Action)>)((local, staging, _) => Reserve(checked(local + staging), true));
            var cpu = (Func<long, string, (Action, Action, Action)>)((bytes, _) => Reserve(bytes, false));
            return new([gpu,cpu,(Func<int,string,byte[]>)((length,purpose)=>
            {
                var reservation=new Lease(cpu(length,purpose));
                try{var bytes=new byte[length];reservation.Commit();arrays.Add(bytes,new(reservation));return bytes;}
                catch{reservation.Dispose();throw;}
            })]);
        }
    }

    // GPU の処理完了が確認できていないネイティブ参照だけをここに保持する。
    internal static class NativeResourceIsolation
    {
        private static readonly ConcurrentBag<ComObject[]> bundles = [];
        internal static void Retain(IEnumerable<ComObject> resources)
        {
            var values = resources.Distinct(ReferenceEqualityComparer.Instance).Cast<ComObject>().ToArray();
            if (values.Length == 0 || values.Any(r => r.NativePointer == 0))
            {
                throw new InvalidOperationException("Writer isolation requires live native resources.");
            }

            bundles.Add(values);
        }
        internal static ComObject[] SnapshotForTests() => bundles.SelectMany(x => x).ToArray();
    }
}

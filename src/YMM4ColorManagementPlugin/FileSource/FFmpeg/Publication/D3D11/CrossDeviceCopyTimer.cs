using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    /// <summary>デバイス間転送の GPU コピーと CPU 同期にかかった時間をミリ秒で記録する。</summary>
    internal readonly record struct CrossDeviceTransferTiming(
        double ProducerGpuCopyMilliseconds,
        double ConsumerGpuCopyMilliseconds,
        double ProducerLockWaitMilliseconds,
        double ConsumerLockWaitMilliseconds,
        double CpuSynchronizationRegistrationMilliseconds,
        double CpuCommandSubmissionMilliseconds,
        double CpuCompletionWaitMilliseconds);

    internal sealed partial class D3D11CrossDeviceCanonicalBridge
    {
        private sealed class CrossDeviceCopyTimer : IDisposable
        {
            private readonly ID3D11Query producerDisjoint;
            private readonly ID3D11Query producerStart;
            private readonly ID3D11Query producerEnd;
            private readonly ID3D11Query consumerDisjoint;
            private readonly ID3D11Query consumerStart;
            private readonly ID3D11Query consumerEnd;

            internal CrossDeviceCopyTimer(ID3D11Device producer, ID3D11Device consumer)
            {
                var created = new List<ID3D11Query>();
                try
                {
                    producerDisjoint = Add(producer, QueryType.TimestampDisjoint);
                    producerStart = Add(producer, QueryType.Timestamp);
                    producerEnd = Add(producer, QueryType.Timestamp);
                    consumerDisjoint = Add(consumer, QueryType.TimestampDisjoint);
                    consumerStart = Add(consumer, QueryType.Timestamp);
                    consumerEnd = Add(consumer, QueryType.Timestamp);
                }
                catch
                {
                    for (var index = created.Count - 1; index >= 0; index--)
                    {
                        created[index].Dispose();
                    }

                    throw;
                }

                ID3D11Query Add(ID3D11Device device, QueryType type)
                {
                    var query = device.CreateQuery(type);
                    created.Add(query);
                    return query;
                }
            }

            internal void BeginProducer(ID3D11DeviceContext context)
            {
                context.Begin(producerDisjoint);
                context.End(producerStart);
            }

            internal void EndProducer(ID3D11DeviceContext context)
            {
                context.End(producerEnd);
                context.End(producerDisjoint);
            }

            internal void BeginConsumer(ID3D11DeviceContext context)
            {
                context.Begin(consumerDisjoint);
                context.End(consumerStart);
            }

            internal void EndConsumer(ID3D11DeviceContext context)
            {
                context.End(consumerEnd);
                context.End(consumerDisjoint);
            }

            internal (double ProducerMilliseconds, double ConsumerMilliseconds)? TryCollect(
                ID3D11DeviceContext producer, ID3D11DeviceContext consumer)
            {
                var producerMilliseconds = TryRead(producer, producerDisjoint, producerStart, producerEnd);
                var consumerMilliseconds = TryRead(consumer, consumerDisjoint, consumerStart, consumerEnd);
                return producerMilliseconds is not null && consumerMilliseconds is not null
                    ? (producerMilliseconds.Value, consumerMilliseconds.Value) : null;
            }

            private static double? TryRead(
                ID3D11DeviceContext context, ID3D11Query disjointQuery,
                ID3D11Query startQuery, ID3D11Query endQuery)
            {
                if (!context.GetData(disjointQuery, AsyncGetDataFlags.DoNotFlush,
                        out QueryDataTimestampDisjoint disjoint)
                    || !context.GetData(startQuery, AsyncGetDataFlags.DoNotFlush, out ulong start)
                    || !context.GetData(endQuery, AsyncGetDataFlags.DoNotFlush, out ulong end)
                    || disjoint.Disjoint || disjoint.Frequency == 0 || end < start)
                {
                    return null;
                }

                return (end - start) * 1000.0 / disjoint.Frequency;
            }

            public void Dispose()
            {
                consumerEnd.Dispose();
                consumerStart.Dispose();
                consumerDisjoint.Dispose();
                producerEnd.Dispose();
                producerStart.Dispose();
                producerDisjoint.Dispose();
            }
        }
    }
}

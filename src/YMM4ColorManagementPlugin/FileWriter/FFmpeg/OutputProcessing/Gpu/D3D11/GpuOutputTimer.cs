using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Memory;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11
{
    /// <summary>色変換から Staging へのコピーまでを GPU の時計で計測します。</summary>
    internal sealed class GpuOutputTimer : IDisposable
    {
        private ID3D11Query? clock;
        private ID3D11Query? start;
        private ID3D11Query? end;
        private bool disabled;
        private bool active;

        internal void Begin(ID3D11Device device, ID3D11DeviceContext context)
        {
            if (disabled)
            {
                return;
            }

            try
            {
                if (clock is null)
                {
                    clock = device.CreateQuery(QueryType.TimestampDisjoint);
                    start = device.CreateQuery(QueryType.Timestamp);
                    end = device.CreateQuery(QueryType.Timestamp);
                }

                context.Begin(clock);
                active = true;
                context.End(start!);
            }
            catch
            {
                disabled = true;
                End(context);
            }
        }

        internal void End(ID3D11DeviceContext context)
        {
            if (!active)
            {
                return;
            }

            active = false;
            try
            {
                context.End(end!);
                context.End(clock!);
            }
            catch
            {
                disabled = true;
            }
        }

        internal double? ReadMilliseconds(ID3D11DeviceContext context)
        {
            if (disabled)
            {
                return null;
            }

            // 読み戻し用の完了点を通過した後に一度だけ照会する。未到着の値は待たない。
            try
            {
                const AsyncGetDataFlags flags = AsyncGetDataFlags.DoNotFlush;
                if (context.GetData(clock!, flags, out QueryDataTimestampDisjoint frequency)
                    && !frequency.Disjoint && frequency.Frequency != 0
                    && context.GetData(start!, flags, out ulong from)
                    && context.GetData(end!, flags, out ulong to) && to >= from)
                {
                    return (to - from) * 1000.0 / frequency.Frequency;
                }
            }
            catch
            {
                disabled = true;
            }

            return null;
        }

        internal void IsolateNative()
        {
            // 完了が確認できないクエリは、同じ命令列の読み戻し資源と一緒に隔離する。
            ID3D11Query?[] queries = [clock, start, end];
            var live = queries.OfType<ID3D11Query>().Where(query => query.NativePointer != 0);
            if (live.Any())
            {
                NativeResourceIsolation.Retain(live);
            }
        }

        public void Dispose()
        {
            Release(end);
            Release(start);
            Release(clock);
        }

        private static void Release(ID3D11Query? query)
        {
            try
            {
                query?.Dispose();
            }
            catch
            {
                // 計測資源の解放エラーを本来の書き出し結果に含めない。
            }
        }
    }
}

using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi;
using System.Runtime.InteropServices;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    /// <summary>RGBA32F への転送配置です。パディングは数値計算に使うサンプル数を変えません。</summary>
    internal sealed class GpuCurveTableLayout
    {
        private readonly float[] values;
        internal GpuCurveTableLayout(CurveTableData table)
        {
            var count = table.Channels.Max(channel => channel.Count);
            if (count < 2)
            {
                throw new ArgumentException("gpu-table-empty");
            }

            TextureHeight = (count + TextureWidth - 1) / TextureWidth;
            values = new float[checked(TextureWidth * TextureHeight * 4)];
            for (var index = 0; index < TextureWidth * TextureHeight; index++)
            {
                for (var channel = 0; channel < 3; channel++)
                {
                    var samples = table.Channels[channel];
                    values[index * 4 + channel] = samples.Count == 0 ? (index == 0 ? 0 : 1) : samples[Math.Min(index, samples.Count - 1)];
                }
            }

            Values = Array.AsReadOnly(values);
        }
        public int TextureWidth => 256;
        public int TextureHeight
        {
            get;
        }
        public IReadOnlyList<float> Values
        {
            get;
        }
        internal bool SameValues(GpuCurveTableLayout other) => TextureHeight == other.TextureHeight
            && MemoryMarshal.AsBytes(values.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(other.values.AsSpan()));
    }
}

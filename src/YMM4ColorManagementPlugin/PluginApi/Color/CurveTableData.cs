namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>数値計算用の三つのサンプル枠です。表を使わない枠は空で、GPU 用のパディングや配置は含みません。</summary>
    internal sealed class CurveTableData
    {
        public CurveTableData(IReadOnlyList<IReadOnlyList<float>> channels)
        {
            ArgumentNullException.ThrowIfNull(channels);
            if (channels.Count != 3)
            {
                throw new ArgumentException("color-table-three-channels-required", nameof(channels));
            }

            var copies = new List<IReadOnlyList<float>>();
            foreach (var channel in channels)
            {
                ArgumentNullException.ThrowIfNull(channel);
                if (channel.Count != 0 && (channel.Count is < 2 or > 65536))
                {
                    throw new ArgumentException("color-table-point-limit", nameof(channels));
                }

                var copy = channel.ToArray();
                if (copy.Any(v => !float.IsFinite(v) || v != 0 && !float.IsNormal(v)))
                {
                    throw new ArgumentException("color-table-float32-unrepresentable", nameof(channels));
                }

                for (var i = 1; i < copy.Length; i++)
                {
                    var difference = copy[i] - copy[i - 1];
                    if (!float.IsFinite(difference) || difference != 0 && !float.IsNormal(difference))
                    {
                        throw new ArgumentException("color-table-float32-difference-unrepresentable", nameof(channels));
                    }
                }
                copies.Add(Array.AsReadOnly(copy));
            }
            Channels = copies.AsReadOnly();
        }
        public IReadOnlyList<IReadOnlyList<float>> Channels
        {
            get;
        }
        internal bool HasStrictInverse(int channel)
        {
            var points = Channels[channel];
            if (points.Count < 2)
            {
                return false;
            }

            for (var i = 1; i < points.Count; i++)
            {
                if (points[i] <= points[i - 1])
                {
                    return false;
                }
            }

            return true;
        }
    }
}

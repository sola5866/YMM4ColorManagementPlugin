using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using NativeColorSpace = Vortice.Direct2D1.ColorSpace;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc
{
    // 同じ描画コンテキストで色変換の定義を共有します。描画グラフには独立した COM 参照が渡ります。
    internal sealed class DirectXIccColorContexts(ID2D1DeviceContext context) : IDisposable
    {
        private const int ProfileLimit = 8;
        private readonly Dictionary<IccRgbProfile, ID2D1ColorContext> profiles = new();
        private ID2D1ColorContext? srgbContext;
        private ID2D1ColorContext? linearContext;

        internal ID2D1ColorContext Borrow(IccRgbProfile? profile, bool srgb)
        {
            ID2D1ColorContext value;
            if (profile is null)
            {
                value = srgb
                    ? srgbContext ??= context.CreateColorContext(NativeColorSpace.Srgb, [])
                    : linearContext ??= PublicRgbImageExecution.CreateLinearContext(context);
            }
            else if (!profiles.TryGetValue(profile, out value!))
            {
                if (profiles.Count == ProfileLimit)
                {
                    var retired = profiles.First();
                    profiles.Remove(retired.Key);
                    retired.Value.Dispose();
                }

                value = context.CreateColorContext(NativeColorSpace.Custom, profile.BytesForColorContext);
                profiles.Add(profile, value);
            }

            return value.QueryInterface<ID2D1ColorContext>();
        }

        public void Dispose()
        {
            var failures = new List<Exception>();
            foreach (var value in profiles.Values.Append(srgbContext).Append(linearContext))
            {
                try
                {
                    value?.Dispose();
                }
                catch (Exception error)
                {
                    failures.Add(error);
                }
            }

            profiles.Clear();
            srgbContext = null;
            linearContext = null;
            if (failures.Count != 0)
            {
                throw new AggregateException("ICC color contexts could not all be released.", failures);
            }
        }
    }
}


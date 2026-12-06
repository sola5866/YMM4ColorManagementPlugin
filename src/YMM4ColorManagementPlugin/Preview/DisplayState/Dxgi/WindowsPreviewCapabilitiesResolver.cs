using System.Globalization;
using System.Numerics;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Preview.DisplayState;

namespace YMM4ColorManagementPlugin.Preview.DisplayState.Dxgi
{
    /// <summary>観測ごとに DXGI の照会用資源を新規に取得し、照会を終えたら解放します。</summary>
    internal sealed class WindowsDisplayCapabilitiesResolver
    {
        private readonly Func<IWindowsDisplayCapabilityFactory> createFactory;
        internal WindowsDisplayCapabilitiesResolver() : this(() => new DxgiFactory()) { }
        internal WindowsDisplayCapabilitiesResolver(Func<IWindowsDisplayCapabilityFactory> createFactory)
            => this.createFactory = createFactory ?? throw new ArgumentNullException(nameof(createFactory));

        internal WindowsDisplayCapabilityObservation Observe(PreviewDisplaySnapshot display)
        {
            var target = display.TargetIdentity;
            if (target is null || target.Monitor == IntPtr.Zero || string.IsNullOrWhiteSpace(target.MonitorDevicePath))
            {
                return WindowsDisplayCapabilityObservation.Unavailable("display-target-identity-unavailable", display.GenerationKey);
            }

            var reason = "dxgi-factory-create";
            try
            {
                using var factory = createFactory();
                if (!factory.IsCurrent)
                {
                    return WindowsDisplayCapabilityObservation.Unavailable("dxgi-factory-stale", display.GenerationKey);
                }

                WindowsDisplayOutputDescription? selected = null;
                int matchCount = 0;
                reason = "dxgi-enumerate-adapters";
                foreach (var adapter in factory.EnumerateAdapters())
                {
                    using (adapter)
                    {
                        // GDI のデスクトップ出力を所有するソース側のアダプターを LUID で特定する。
                        if (adapter.Luid != target.SourceAdapterLuid)
                        {
                            continue;
                        }

                        reason = "dxgi-enumerate-outputs";
                        foreach (var output in adapter.EnumerateOutputs())
                        {
                            using (output)
                            {
                                reason = "dxgi-output-identity";
                                var identity = output.ReadIdentity();
                                if (!identity.AttachedToDesktop || identity.Monitor != target.Monitor
                                    || !string.Equals(identity.DeviceName, target.DisplayDeviceName, StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }

                                reason = "dxgi-output-description";
                                var values = output.Read();
                                if (!values.AttachedToDesktop || values.Monitor != target.Monitor
                                    || !string.Equals(values.DeviceName, target.DisplayDeviceName, StringComparison.OrdinalIgnoreCase))
                                {
                                    return WindowsDisplayCapabilityObservation.Unavailable("dxgi-output-changed", display.GenerationKey);
                                }

                                selected = values;
                                matchCount++;
                            }
                        }
                    }
                }
                if (!factory.IsCurrent)
                {
                    return WindowsDisplayCapabilityObservation.Unavailable("dxgi-factory-stale", display.GenerationKey);
                }

                return matchCount == 1
                    ? new(selected, "dxgi-windows-reported", display.GenerationKey)
                    : WindowsDisplayCapabilityObservation.Unavailable(matchCount == 0 ? "dxgi-output-not-found" : "dxgi-output-ambiguous", display.GenerationKey);
            }
            catch (Exception ex)
            {
                // インターフェース、ドライバー、資源の後片付けでの例外は、観測できなかった理由として返す。
                return WindowsDisplayCapabilityObservation.Unavailable(
                    reason + "-failed-" + ex.GetType().Name + "-" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture), display.GenerationKey);
            }
        }

        private sealed class DxgiFactory : IWindowsDisplayCapabilityFactory
        {
            private readonly IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            public bool IsCurrent => factory.IsCurrent;
            public IEnumerable<IWindowsDisplayCapabilityAdapter> EnumerateAdapters()
            {
                for (int index = 0; index < 64; index++)
                {
                    var result = factory.EnumAdapters1(index, out var adapter);
                    if (result.Code == unchecked((int)0x887A0002))
                    {
                        yield break;
                    }

                    result.CheckError();
                    yield return new DxgiAdapter(adapter);
                }
                throw new InvalidOperationException("DXGI adapter enumeration limit exceeded");
            }
            public void Dispose() => factory.Dispose();
        }

        private sealed class DxgiAdapter(IDXGIAdapter1 adapter) : IWindowsDisplayCapabilityAdapter
        {
            public long Luid
            {
                get
                {
                    var value = adapter.Description.Luid;
                    return ((long)value.HighPart << 32) | value.LowPart;
                }
            }
            public IEnumerable<IWindowsDisplayCapabilityOutput> EnumerateOutputs()
            {
                for (int index = 0; index < 64; index++)
                {
                    var result = adapter.EnumOutputs(index, out var output);
                    if (result.Code == unchecked((int)0x887A0002))
                    {
                        yield break;
                    }

                    result.CheckError();
                    yield return new DxgiOutput(output);
                }
                throw new InvalidOperationException("DXGI output enumeration limit exceeded");
            }
            public void Dispose() => adapter.Dispose();
        }

        private sealed class DxgiOutput(IDXGIOutput output) : IWindowsDisplayCapabilityOutput
        {
            public (IntPtr Monitor, string DeviceName, bool AttachedToDesktop) ReadIdentity()
            {
                var value = output.Description;
                return (value.Monitor, value.DeviceName, value.AttachedToDesktop);
            }
            public WindowsDisplayOutputDescription Read()
            {
                using var extended = output.QueryInterface<IDXGIOutput6>();
                var value = extended.Description1;
                return new(value.Monitor, value.DeviceName, value.AttachedToDesktop, value.BitsPerColor,
                    (int)value.ColorSpace, value.MinLuminance, value.MaxLuminance, value.MaxFullFrameLuminance,
                    Copy(value.RedPrimary), Copy(value.GreenPrimary), Copy(value.BluePrimary), Copy(value.WhitePoint));
            }
            private static Vector2 Copy(float[] xy) => xy is { Length: 2 }
                ? new(xy[0], xy[1]) : throw new InvalidOperationException("DXGI chromaticity shape invalid");
            public void Dispose() => output.Dispose();
        }
    }
}

using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery;
using YMM4ColorManagementPlugin.Preview.Settings;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;
namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Presentation
{
    // ネイティブ描画先との対応だけを弱参照で保持する。フレームとその方針の確定値はホストが管理する。
    internal static class NativeDisplayTargets
    {
        internal sealed record DisplayConfirmation(FrameStamp Frame, string DisplayGeneration, long SettingsGeneration, long TargetGeneration, long ObservationRevision, long FeatureRevision = 0);
        internal sealed class Binding(WindowsPreviewOwner owner, IntPtr hwnd, PreviewDisplayRouteDecision decision)
        {
            internal readonly WindowsPreviewOwner Owner = owner;
            internal readonly IntPtr Hwnd = hwnd;
            internal PreviewDisplayRouteDecision Decision = decision;
            internal PreviewTargetActualDescriptor? Actual;
            internal bool ForceStock;
            internal bool ObservationSuspended;
            internal bool FeatureSuspended;
            internal PreviewCommittedSettings Preferences = owner.CapturePreferences();
            internal void CapturePreferences() => Preferences = Owner.CapturePreferences();
            internal DisplayConfirmation? Confirmation;
            private readonly (Func<object, nint, int, int, long, IDisposable?> Take,
                Action<object, nint, int, int, long, IDisposable> Return, Action Release) presentation = owner.CreatePresentation();

            internal WindowsPreviewOwner.FrameResources TakeResources(YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext devices,
                int width, int height, long generation, HostObjectId source)
            {
                var idle = presentation.Take(devices, devices.DeviceContext.NativePointer, width, height, generation);
                if (idle is WindowsPreviewOwner.FrameResources reusable)
                {
                    reusable.Reuse();
                    return reusable;
                }
                if (idle is not null)
                {
                    idle.Dispose();
                    throw new InvalidOperationException("Preview returned an incompatible presentation resource.");
                }
                return new(devices, width, height, generation, generation + "|" + source);
            }

            // 呼び出し側が、この描画の GPU 完了を確認してから返す。
            internal void ReturnCompletedResources(WindowsPreviewOwner.FrameResources resources, ref Exception? failure)
            {
                resources.EndFrame(ref failure);
                if (failure is null)
                {
                    WindowsPreviewOwner.FrameResources.Cleanup(() => resources.ReturnTo(presentation.Return), ref failure);
                }

                if (failure is not null)
                {
                    WindowsPreviewOwner.FrameResources.Cleanup(resources.Dispose, ref failure);
                }
            }

            internal void ReleaseResources() => presentation.Release();
        }

        private sealed class TargetChange(Binding binding, PreviewTargetRequest request,
            IDisposable use, bool creating) : INativePreviewTargetChange
        {
            private IDisposable? lease = use;
            public PreviewTargetRequest Request { get; } = request;

            public void Commit(object target, PreviewTargetActualDescriptor actual)
            {
                Track(target);
                binding.Actual = actual;
                if (creating)
                {
                    binding.Owner.TraceStartup("target-result",
                        $"hwnd={binding.Hwnd};generation={actual.TargetGeneration};width={actual.Width};height={actual.Height};format={actual.PixelFormat}");
                }
            }

            public void Fail(object target, Exception error)
            {
                Track(target);
                binding.Owner.Fail(error);
            }

            private void Track(object target)
            {
                if (!creating || bindings.TryGetValue(target, out _))
                {
                    return;
                }

                bindings.Add(target, binding);
                binding.Owner.Track(target);
            }

            public void Dispose() => Interlocked.Exchange(ref lease, null)?.Dispose();
        }

        internal sealed class Callbacks(WindowsPreviewOwner owner) : INativePreviewTargetCallbacks
        {
            public INativePreviewTargetChange? BeginCreate(nint window)
            {
                if (owner.Enter(false) is not { } use)
                {
                    return null;
                }

                try
                {
                    owner.TraceStartup("target-prefix", $"hwnd={window}");
                    var binding = new Binding(owner, window, owner.Observe(window));
                    return new TargetChange(binding, Request(binding), use, creating: true);
                }
                catch { use.Dispose(); throw; }
            }

            public INativePreviewTargetChange? BeginResize(object target)
            {
                if (Get(target) is not { } binding || !ReferenceEquals(binding.Owner, owner))
                {
                    return null;
                }

                var use = owner.Enter(true) ?? throw new InvalidOperationException("Target owner detached before restoration.");
                try
                {
                    binding.ReleaseResources();
                    Volatile.Write(ref binding.Confirmation, null);
                    if (!owner.IsClosing && !ReferenceEquals(recreating, binding))
                    {
                        binding.Decision = owner.Observe(binding.Hwnd);
                        binding.CapturePreferences();
                    }
                    return new TargetChange(binding, Request(binding), use, creating: false);
                }
                catch { use.Dispose(); throw; }
            }

            public IDisposable? BeginDispose(object target)
                => Get(target) is { } binding && ReferenceEquals(binding.Owner, owner) ? owner.Enter(true) : null;

            public void EndDispose(object target, Exception? error)
            {
                if (error is null)
                {
                    WindowsPreviewOwner.TargetDisposed(target);
                }
                else
                {
                    owner.Fail(error);
                }
            }
        }

        private static readonly ConditionalWeakTable<object, Binding> bindings = new();
        [ThreadStatic] private static Binding? recreating;

        private static PreviewTargetRequest Request(Binding binding)
            => binding.Owner.IsClosing || binding.ForceStock || !binding.Preferences.Features.ColorDisplayEnabled
                ? new()
                {
                    PixelFormat = PixelFormat.Bgra8Unorm,
                    AlphaMode = AlphaMode.Premultiplied,
                    ColorSpace = PreviewTargetColorSpace.Srgb,
                    RequestRevision = 0,
                    DeliveryAllowed = false,
                    Reason = "stock-target"
                }
                : new()
                {
                    PixelFormat = binding.Decision.NativePixelFormat(),
                    AlphaMode = AlphaMode.Premultiplied,
                    ColorSpace = binding.Decision.NativeColorSpace(),
                    RequestRevision = 1,
                    DeliveryAllowed = binding.Decision.IsAvailable,
                    Reason = binding.Decision.Reason
                };

        internal static Binding? Get(object target) => bindings.TryGetValue(target, out var binding) ? binding : null;

        internal static PreviewTargetActualDescriptor InspectActual(object target)
        {
            var binding = Get(target) ?? throw new InvalidOperationException("Target binding absent.");
            return binding.Actual = binding.Owner.NativeTargets.ReadActual(target, Request(binding));
        }

        internal static void RestoreStock(object target)
        {
            var binding = Get(target) ?? throw new InvalidOperationException("Target binding absent.");
            Volatile.Write(ref binding.Confirmation, null);
            binding.ForceStock = true;
            binding.Owner.NativeTargets.RestoreStandard(target);
        }

        internal static void Recreate(object target)
        {
            if (Get(target) is not { Actual: { } actual } binding)
            {
                throw new InvalidOperationException("Target owner absent.");
            }

            if (recreating is not null)
            {
                throw new InvalidOperationException("Nested managed target resize.");
            }

            binding.ForceStock = false;
            recreating = binding;
            // Resize 中は、今の Draw が受付済みの表示条件を引き継ぐ。
            try
            {
                binding.Owner.NativeTargets.Resize(target, actual.Width, actual.Height);
            }
            finally { recreating = null; }
        }

        internal static void Forget(object target)
        {
            Get(target)?.ReleaseResources();
            bindings.Remove(target);
        }
    }
}

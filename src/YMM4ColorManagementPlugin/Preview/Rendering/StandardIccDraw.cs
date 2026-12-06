using System.Collections.Concurrent;
using System.Diagnostics;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.WIC;
using YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc;

namespace YMM4ColorManagementPlugin.Preview.Rendering
{
    internal sealed class StandardIccDraw : IDisposable
    {
        private static readonly ConcurrentBag<StandardIccDraw> unconfirmed = new();
        private readonly ID2D1ColorContext? input, destination;
        private readonly Vortice.Direct2D1.Effects.ColorManagement? effect;
        private readonly ID2D1Image? output;
        private readonly ID3D11Device? device;
        private readonly ID3D11DeviceContext? queue;
        private readonly ID3D11Query? query;
        private bool pending;

        internal StandardIccDraw(ID2D1DeviceContext context, MonitorColorProfileDescriptor profile)
        {
            try
            {
                using var direct2D = context.Device;
                using var direct2D2 = direct2D.QueryInterface<ID2D1Device2>();
                using var dxgi = direct2D2.DxgiDevice;
                device = dxgi.QueryInterface<ID3D11Device>();
                queue = device.ImmediateContext;
                query = device.CreateQuery(QueryType.Event);

                input = context.CreateColorContext(ColorSpace.Srgb, []);
                using var factory = new IWICImagingFactory();
                using var color = factory.CreateColorContext();
                var bytes = profile.CopyBytes();
                color.InitializeFromMemory(bytes, bytes.Length).CheckError();
                destination = context.CreateColorContextFromWicColorContext(color);
                effect = new(context)
                {
                    SourceColorContext = input,
                    DestinationColorContext = destination,
                    SourceRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric,
                    DestinationRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric,
                    AlphaMode = ColorManagementAlphaMode.Premultiplied,
                };
                output = effect.Output;
            }
            catch { Dispose(); throw; }
        }

        // Effect が入力画像の COM 参照を保持し、GPU 完了後に切り離す。
        internal ID2D1Image Bind(ID2D1Image image)
        {
            effect!.SetInput(0, image, true);
            return output!;
        }

        internal void Submit()
        {
            queue!.End(query!);
            pending = true;
        }

        internal bool TryRecycle()
        {
            if (!pending)
            {
                return true;
            }

            if (!queue!.GetData(query!, AsyncGetDataFlags.DoNotFlush, out int signaled) || signaled == 0)
            {
                return false;
            }

            effect!.SetInput(0, null, true);
            pending = false;
            return true;
        }

        internal void WaitUntilReusable()
        {
            if (TryRecycle())
            {
                return;
            }

            queue!.Flush();
            var started = Stopwatch.GetTimestamp();
            while (!TryRecycle())
            {
                device!.DeviceRemovedReason.CheckError();
                if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(5))
                {
                    throw new TimeoutException("The monitor ICC preview draw did not retire on its graphics queue.");
                }

                Thread.Yield();
            }
        }

        internal void Isolate() => unconfirmed.Add(this);

        public void Dispose()
        {
            output?.Dispose();
            effect?.Dispose();
            destination?.Dispose();
            input?.Dispose();
            query?.Dispose();
            queue?.Dispose();
            device?.Dispose();
        }
    }

    internal sealed class StandardIccDrawPool
    {
        internal static Action<MonitorColorProfileDescriptor, bool>? IccResourceChangedForTests;

        internal const int Capacity = 3;

        // 提出順に保持し、全スロットが使用中のときだけ最も古い完了を待つ。
        private readonly List<Slot> slots = new(Capacity);
        private Slot? borrowed;

        internal StandardIccDraw? Rent(ID2D1DeviceContext context, string displayIdentity, MonitorColorProfileDescriptor? profile)
        {
            if (borrowed is not null)
            {
                throw new InvalidOperationException("The ICC draw is already in use.");
            }

            Slot? available = null;
            for (var index = 0; index < slots.Count;)
            {
                var slot = slots[index];
                if (Recycle(slot, wait: false))
                {
                    if (!slot.Matches(displayIdentity, profile))
                    {
                        Release(slot);
                        continue;
                    }
                    available ??= slot;
                }
                index++;
            }
            if (profile is null)
            {
                return null;
            }

            if (available is null && slots.Count == Capacity)
            {
                var oldest = slots[0];
                Recycle(oldest, wait: true);
                if (oldest.Matches(displayIdentity, profile))
                {
                    available = oldest;
                }
                else
                {
                    Release(oldest);
                }
            }
            if (available is null)
            {
                available = new Slot(displayIdentity, profile, new StandardIccDraw(context, profile));
                slots.Add(available);
                IccResourceChangedForTests?.Invoke(profile, true);
            }
            borrowed = available;
            slots.Remove(available);
            slots.Add(available);
            return available.Draw;
        }

        internal void Complete(StandardIccDraw draw, bool submitted)
        {
            if (borrowed is not { } slot || !ReferenceEquals(draw, slot.Draw))
            {
                throw new InvalidOperationException("The ICC draw no longer owns its slot.");
            }

            borrowed = null;
            if (!submitted)
            {
                Isolate(slot);
                return;
            }
            try
            {
                draw.Submit();
            }
            catch
            {
                Isolate(slot);
                throw;
            }
        }

        internal void Retire()
        {
            foreach (var slot in slots.ToArray())
            {
                if (ReferenceEquals(slot, borrowed))
                {
                    borrowed = null;
                    Isolate(slot);
                    Trace.WriteLine("The ICC input is still borrowed during native retirement.");
                    continue;
                }
                try
                {
                    Recycle(slot, wait: true);
                    Release(slot);
                }
                catch (Exception error)
                {
                    // 完了を示せない資源は残して、ネイティブ側の破棄を続行できるようにする。
                    Trace.WriteLine($"The native ICC resources could not be retired: {error.Message}");
                }
            }
        }

        private bool Recycle(Slot slot, bool wait)
        {
            try
            {
                if (!wait)
                {
                    return slot.Draw.TryRecycle();
                }

                slot.Draw.WaitUntilReusable();
                return true;
            }
            catch
            {
                Isolate(slot);
                throw;
            }
        }

        private void Release(Slot slot)
        {
            slots.Remove(slot);
            slot.Draw.Dispose();
            IccResourceChangedForTests?.Invoke(slot.Profile, false);
        }

        private void Isolate(Slot slot)
        {
            slots.Remove(slot);
            slot.Draw.Isolate();
        }

        private sealed record Slot(string DisplayIdentity, MonitorColorProfileDescriptor Profile, StandardIccDraw Draw)
        {
            internal bool Matches(string displayIdentity, MonitorColorProfileDescriptor? profile)
                => DisplayIdentity == displayIdentity && ReferenceEquals(Profile, profile);
        }
    }
}

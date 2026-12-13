using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal sealed partial class ColorGraphicsSession
    {
        public ColorStatus UseBrushInput(IColorSourceOutput source, ColorOutputAction bind, ColorUpdateId? expected = null)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(bind);
            var status = CheckAccess();
            if (status != ColorStatus.Success)
            {
                return status;
            }

            var drawing = ColorBrushUpdate.Current;
            if (drawing is null)
            {
                return ColorStatus.Unsupported;
            }

            if (!drawing.SharesDevice(DeviceContext))
            {
                return ColorStatus.WrongDevice;
            }

            if (IsDrawOpen || ColorBrushBinding.Current is not null)
            {
                return ColorStatus.Busy;
            }

            return source.UseOutput(frame => BindBrushInput(drawing, frame, bind), expected);
        }

        private ColorStatus BindBrushInput(ColorBrushUpdate drawing, scoped ColorGraphView frame, ColorOutputAction bind)
        {
            if (frame.DrawSession is not ColorGraphicsSession owner || !Matches(owner))
            {
                return ColorStatus.WrongDevice;
            }

            if (frame.RetainForBrush is not { } retain)
            {
                return ColorStatus.Unsupported;
            }

            IDisposable? child = retain();
            try
            {
                var binding = new ColorBrushBinding(this, frame.BorrowedImage.NativePointer);
                var dependency = new FrameImageHold(frame.BorrowedImage.QueryInterface<ID2D1Image>(), [child], binding);
                child = null;
                try
                {
                    return binding.Bind(frame, bind);
                }
                finally
                {
                    // 途中例外でもブラシに入力が設定済みの場合があるため、親の後片付けに渡す。
                    drawing.Adopt(dependency);
                }
            }
            finally
            {
                child?.Dispose();
            }
        }
    }

    internal sealed class ColorBrushUpdate : IDisposable
    {
        [ThreadStatic] private static ColorBrushUpdate? current;
        private readonly ColorBrushUpdate? previous;
        private readonly ID2D1DeviceContext? context;
        private readonly Action<FrameImageHold>? adopt;

        internal ColorBrushUpdate(ID2D1DeviceContext? context, Action<FrameImageHold>? adopt)
        {
            previous = current;
            this.adopt = adopt;
            this.context = context;
            current = context is { NativePointer: not 0 } && adopt is not null ? this : null;
        }

        internal static ColorBrushUpdate? Current => current;

        internal bool SharesDevice(ID2D1DeviceContext child)
        {
            if (context!.NativePointer == child.NativePointer)
            {
                return true;
            }

            // 標準アイテムの描画コンテキストは親と別でも、同じ D2D デバイス上の画像を接続できる。
            using var parentDevice = context.Device;
            using var childDevice = child.Device;
            return parentDevice.NativePointer != 0 && parentDevice.NativePointer == childDevice.NativePointer;
        }

        internal void Adopt(FrameImageHold hold) => adopt!(hold);
        public void Dispose() => current = previous;
    }

    // 子の出力に連結した SDK 色変換も、親の評価が終わるまで設定を固定する。
    internal sealed class ColorBrushBinding(ColorGraphicsSession session, nint input) : IDisposable
    {
        [ThreadStatic] private static ColorBrushBinding? current;
        private readonly List<(nint Output, DirectXColorTransformNode Node)> nodes = [];
        internal static ColorBrushBinding? Current => current;

        internal ColorStatus Bind(scoped ColorGraphView frame, ColorOutputAction bind)
        {
            current = this;
            try
            {
                // 接続だけを行うため、UseOutput が直接描画の完了を待つマーカーは伝えない。
                return bind(new(frame.BorrowedImage, frame.Info, frame.OnUnprovenSubmission,
                    frame.SurfaceBounds, frame.DrawSession, requiresGpuCompletion: frame.RequiresGpuCompletion));
            }
            finally
            {
                current = null;
            }
        }

        internal void RetainTransform(ColorGraphicsSession owner, DirectXColorTransformNode node, nint source, nint output)
        {
            if (!session.Matches(owner) || (source != input && !nodes.Exists(item => item.Output == source)) ||
                nodes.Exists(item => item.Output == output))
            {
                return;
            }

            nodes.EnsureCapacity(nodes.Count + 1);
            node.BeginBrushUse();
            nodes.Add((output, node));
        }

        public void Dispose()
        {
            List<Exception>? failures = null;
            for (var index = nodes.Count - 1; index >= 0; index--)
            {
                try { nodes[index].Node.EndBrushUse(); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }

            if (failures is not null)
            {
                throw new AggregateException(failures);
            }
        }
    }
}

using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.Brushes;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private ID2D1Image? ReadSceneBrush(ITimelineSource source, TimeSpan time, TimelineSourceUsage usage,
            BrushCompositionConnection.Target drawing)
        {
            if (current.Value is not { } parent || FindReadableNativeTimeline(source) is not { } native)
            {
                source.Update(time, usage);
                return null;
            }

            return UpdateSceneChild(parent, source, native, time, usage, drawing.Color).Image;
        }

        private SceneRgb UpdateSceneChild(TimelineUpdateScope parent, ITimelineSource source, object native,
            TimeSpan time, TimelineSourceUsage usage, ResolvedRgbColor? target)
        {
            parent.Scope.RequireCurrent();
            if (parent.Scene is not null || parent.SceneBrush is not null || parent.Transition is not null ||
                ((parent.Ordinary is not null || parent.Scope.Inputs.IsExecuting) && parent.Ordinary?.CallingNative != true))
            {
                throw new InvalidOperationException("The selected Scene brush has no idle parent drawing.");
            }

            var member = NativeTimelineRootScopeConnection.ObserveMember(native);
            for (var ancestor = parent; ancestor is not null; ancestor = ancestor.Parent ?? ancestor.ItemCompositionRoot)
            {
                if (ReferenceEquals(ancestor.Scope.Native, native) || ReferenceEquals(ancestor.Scope.Member, member))
                {
                    throw new InvalidOperationException("The selected Scene read would recurse into its parent or ancestor.");
                }
            }

            if (FrameExecutionToken.ResolveDomain(usage.ToString()) != parent.Scope.Token.Frame.Domain)
            {
                throw new InvalidOperationException("The selected Scene read has a different execution domain from its parent.");
            }

            if (!parent.Scope.Admission.IsCurrent(member, out _))
            {
                throw new InvalidOperationException("The selected Scene is outside its parent's Project.");
            }

            lock (gate)
            {
                if (directCompositeOwners.ContainsKey(native))
                {
                    throw new InvalidOperationException("The parent drawing still owns this composite child's command list.");
                }
            }

            var request = new SceneBrushRead(native, time, usage, target);
            parent.SceneBrush = request;
            try
            {
                source.Update(time, usage);
                parent.Scope.RequireCurrent();
                if (request.Direct is { } direct)
                {
                    return direct;
                }

                var (copy, color) = request.TakeCopy();
                // ブラシが記録した命令は親が後で評価する。借用の返却とは別に、
                // 親グラフが実体化した入力と画像の参照を保持する。
                parent.OwnGraphInput(copy);
                var image = copy.RetainNativeImage(parent.Scope.Context);
                parent.OwnGraphImage(image);
                return new(image, color);
            }
            finally
            {
                parent.SceneBrush = null;
                request.Dispose();
            }
        }

        internal sealed record SceneRgb(ID2D1Image Image, ResolvedRgbColor Color);

        private static ResolvedRgbColor ResolveSceneColor(RgbColorDescription? color)
            => color?.Resolved ?? throw new InvalidOperationException("The selected Scene did not complete a resolved RGB description.");

        private bool TryConnectDirectSceneBrush(TimelineUpdateScope child, ID2D1Image graph, SceneBrushRead brush)
        {
            if (graph is not ID2D1CommandList ||
                child.Parent is not { ItemCompositionRoot: { } root } parent || root.Scope.IsNested ||
                child.DirectCompositeUses.Count != 0 || !brush.MatchesDrawingColor(child.Working))
            {
                return false;
            }

            // このアイテムを描くルートに子の変更禁止と画像参照を移す。
            // プレビューとWriterは最終描画完了まで、実体化経路はその描画の完了まで保持する。
            var color = ResolveSceneColor(child.Working.FrozenColor);
            var held = RetainDirectCompositeChild(child, parent, root, graph);
            brush.CompleteDirect(held, color);
            DirectCompositeProbeForTests?.Invoke("scene-brush-connected", child.Scope, held.Image);
            return true;
        }

        private sealed class SceneBrushRead(object native, TimeSpan time, TimelineSourceUsage usage, ResolvedRgbColor? drawing) : IDisposable
        {
            private DirectXTransformOutputLease? captured;
            private ResolvedRgbColor? capturedColor;
            internal EffectColorDescription? Target
            {
                get;
            } = drawing is { } color
                ? new(ColorEncoding.FromProgram(color.Plan), color.Pixels,
                    new(color.Semantics.ReferenceKind, color.Pixels.ReferenceWhite, color.Pixels.NominalPeak), EffectSignalKind.Other)
                {
                    RgbSemantics = color.Semantics
                }
                : null;
            internal SceneRgb? Direct
            {
                get; private set;
            }
            private bool HasOutput => captured is not null || Direct is not null;

            internal bool MatchesDrawingColor(EffectColorDescription color)
                => Target is not { } target || (color.Encoding.Equals(target.Encoding) && color.Pixels == target.Pixels &&
                    color.RgbSemantics == target.RgbSemantics);

            internal void RequireSource(object source, TimeSpan position, TimelineSourceUsage actualUsage)
            {
                if (!ReferenceEquals(native, source) || time != position || usage != actualUsage || HasOutput)
                {
                    throw new InvalidOperationException("Scene brush input changed before its standard Update.");
                }
            }

            internal void CompleteDirect(DirectCompositeUse held, ResolvedRgbColor color)
            {
                if (!ReferenceEquals(native, held.Child) || HasOutput)
                {
                    throw new InvalidOperationException("Scene brush image differs from the selected Update.");
                }

                Direct = new(held.Image, color);
            }

            internal void Complete(NativeTimelineRootScopeConnection.Scope scope, DirectXTransformOutputLease copy,
                EffectColorDescription working)
            {
                var header = copy.Info;
                var expected = Target ?? working;
                if (!ReferenceEquals(native, scope.Native) || HasOutput || header.Frame != scope.Token.Frame ||
                    header.Context != scope.Token.Context || !header.PixelEncoding.Equals(expected.Encoding) ||
                    header.Encoding != expected.Pixels || header.RgbSemantics != expected.RgbSemantics)
                {
                    throw new InvalidOperationException("Scene brush RGB differs from the selected Update and drawing color.");
                }
                // 完成ヘッダーと照合した、変換の塗り先または子のタイムラインカラースペースを渡す。
                capturedColor = drawing ?? ResolveSceneColor(working.FrozenColor);
                captured = (DirectXTransformOutputLease)copy.Retain();
            }

            internal (DirectXTransformOutputLease Copy, ResolvedRgbColor Color) TakeCopy()
            {
                var color = capturedColor
                    ?? throw new InvalidOperationException("The selected Scene brush did not complete its drawing color.");
                var copy = Interlocked.Exchange(ref captured, null)
                    ?? throw new InvalidOperationException("The selected Scene brush Update did not provide a complete RGB image.");
                return (copy, color);
            }

            public void Dispose() => Interlocked.Exchange(ref captured, null)?.Dispose();
        }
    }
}

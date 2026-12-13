using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using ColorHost = YMM4ColorManagementPlugin.Rendering.DirectX.ColorManagement;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing
{
    // CST と単体マッピングは同じ公開ノードで処理する。標準経路の処理器は色の文脈がないときに使う。
    internal sealed class ColorSpaceTransformVideoEffectProcessor : IColorVideoEffectProcessor, IColorEffectPreviewInputSource
    {
        private readonly CstManagedState item;
        private readonly IGraphicsDevicesAndContext graphics;
        private readonly IVideoEffectProcessor standard;
        private IColorGraphicsSession? session;
        private IColorTransformNode? node;
        private ID2D1Image? input;
        private ID2D1Image? output;
        private ID2D1CommandList? emptyOutput;
        private ColorEffectContext? context;
        private readonly bool standalone;
        private bool standardInputConnected;
        private bool disposed;

        internal ColorSpaceTransformVideoEffectProcessor(CstManagedState item, IGraphicsDevicesAndContext graphics,
            IVideoEffectProcessor standard, bool managed)
        {
            this.item = item;
            this.graphics = graphics;
            this.standard = standard;
            standalone = !managed;
            if (standalone)
            {
                return;
            }

            try
            {
                item.AdoptManagedObservation();
            }
            catch
            {
                item.RestoreStandardObservation();
                throw;
            }
        }

        public IColorEffectPreviewInputObserver PreviewInputObserver => item;

        public ColorInputKinds InputKinds => ColorInputKinds.NumericRgb | ColorInputKinds.IccRgb | ColorInputKinds.Unknown;

        public ColorEffectContext? ColorContext
        {
            set
            {
                context = value;
                ResetPublication();
            }
        }

        public ColorOutputInfo OutputColor { get; private set; }

        public ID2D1Image Output
        {
            get
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (standalone && output is null && context is null)
                {
                    return standard.Output;
                }
                return output ?? (emptyOutput ??= CreateEmptyOutput());
            }
        }

        public void SetInput(ID2D1Image? image)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ResetPublication();
            // 単体では YMM4 が Update 前に参照する標準グラフをここで接続する。
            // 同じ COM ポインターでも前回のラッパーの借用は今回の SetInput で終わる。
            if (standalone && image is not null)
            {
                standard.SetInput(image);
                standardInputConnected = true;
                input = image;
                return;
            }

            if (standardInputConnected)
            {
                standard.ClearInput();
                standardInputConnected = false;
            }

            input = image;
            if (image is null)
            {
                node?.ClearInput();
            }
        }

        public DrawDescription Update(EffectDescription description)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var frame = context;
            context = null;
            ResetPublication();
            if (input is not { } image)
            {
                OutputColor = ColorOutputInfo.Empty;
                return description.DrawDescription;
            }

            if (frame is not { } color)
            {
                if (!standardInputConnected)
                {
                    standard.SetInput(image);
                    standardInputConnected = true;
                }

                var draw = standard.Update(description);
                output = standard.Output;
                return draw;
            }

            if (standardInputConnected)
            {
                standard.ClearInput();
                standardInputConnected = false;
            }

            item.AdoptManagedObservation();
            var settings = item.Freeze();
            var project = settings.ObservedProjectContext;
            var plan = CstGraphPlan.Resolve(settings, color, description.Usage, project,
                out var tone, out var toneError, out var toneRevision);
            var graph = GetTransform();
            var result = graph.Update(image, color.Input, plan.Transform, plan.Conditions);
            if (result.Status is ColorStatus.WrongThread or ColorStatus.WrongDevice)
            {
                // 効果の実行を別のスレッドやデバイスへ引き継げない場合は、現在の描画環境で作り直す。
                ReleaseGraph();
                graph = GetTransform();
                result = graph.Update(image, color.Input, plan.Transform, plan.Conditions);
            }

            var converted = Require(result);
            if (toneError is null)
            {
                settings.AcceptTone(tone, toneRevision, project, plan.Transform.Mapping!.Tone);
            }
            else
            {
                settings.RejectTone(toneError, toneRevision, observationProject: project);
            }

            output = graph.Output;
            OutputColor = ColorOutputInfo.FromImage(converted with
            {
                ToneOutputPeakNits = plan.LutWhiteNits ?? converted.ToneOutputPeakNits,
                ReferencePeakNits = plan.ReferencePeakNits ?? converted.ReferencePeakNits,
            });
            return description.DrawDescription;
        }

        public void ClearInput()
        {
            SetInput(null);
            context = null;
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            input = null;
            context = null;
            ResetPublication();

            try
            {
                ReleaseGraph();
            }
            finally
            {
                try
                {
                    emptyOutput?.Dispose();
                }
                finally
                {
                    standard.Dispose();
                }
            }
        }

        private void ResetPublication()
        {
            output = null;
            OutputColor = default;
        }

        private IColorTransformNode GetTransform()
        {
            if (node is { } existing)
            {
                return existing;
            }

            var host = Require(ColorHost.TryGetHost());
            if (host.GetFeatureStatus(ColorFeature.Transforms) != ColorStatus.Success)
            {
                throw new NotSupportedException("cst-fp32-shared-transform-unavailable");
            }

            var bound = Require(host.TryBind(graphics));
            try
            {
                var created = Require(bound.Transforms.CreateGraphTransform());
                session = bound;
                node = created;
                return created;
            }
            catch
            {
                bound.Dispose();
                throw;
            }
        }

        private void ReleaseGraph()
        {
            var ownedNode = node;
            var ownedSession = session;
            node = null;
            session = null;

            try
            {
                ownedNode?.Dispose();
            }
            finally
            {
                ownedSession?.Dispose();
            }
        }

        private ID2D1CommandList CreateEmptyOutput()
        {
            var image = graphics.DeviceContext.CreateCommandList();
            try
            {
                image.Close();
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private static T Require<T>(ColorResult<T> result)
            => result.TryGet(out var value) ? value : throw new NotSupportedException(
                $"cst-graph-conversion:{result.Status}:{result.Detail}");
    }
}

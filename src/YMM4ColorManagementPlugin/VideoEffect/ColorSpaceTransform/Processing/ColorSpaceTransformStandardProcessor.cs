using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing
{
    internal sealed class ColorSpaceTransformStandardProcessor(
        ColorSpaceTransformVideoEffect effect,
        IGraphicsDevicesAndContext devices) : IVideoEffectProcessor
    {
        private readonly object gate = new();

        // 入力画像は YMM4 から借りる。保持した出力画像やフレームは、この処理器が解放する。
        private ID2D1Image? input;
        private ID2D1Image? managedOutput;
        private ID2D1Image? graphOutput;
        private AffineTransform2D? graph;
        private CstNativeExecutor? execution;
        private CstNativeOutput? currentFrame;

        private bool disposed;
        private bool usesManagedRoute;
        private bool hasStartedUpdate;

        public ID2D1Image Output
        {
            get
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    return usesManagedRoute
                        ? managedOutput ?? input ?? throw new InvalidOperationException("The CST processor has no input image.")
                        : graphOutput ?? throw new InvalidOperationException("The CST processor has no input image.");
                }
            }
        }

        public void SetInput(ID2D1Image? value)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                ReleaseOutput();
                input = value;

                if (!usesManagedRoute && value is not null)
                {
                    EnsureGraph();
                    graph!.TransformMatrix = Matrix3x2.Identity;
                    graph.SetInput(0, value, true);
                }
            }
        }

        /// <summary>標準経路で色変換し、結果を <see cref="Output"/> に反映します。</summary>
        /// <param name="description">変換計画の判定に使う用途と、返却する描画情報を含みます。</param>
        /// <returns>YMM4 から受け取った描画情報をそのまま返します。</returns>
        public DrawDescription Update(EffectDescription description)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (usesManagedRoute)
                {
                    throw new InvalidOperationException("cst-managed-scope-required");
                }

                if (input is null)
                {
                    throw new InvalidOperationException("The CST processor has no input image.");
                }

                hasStartedUpdate = true;
                EnsureGraph();
                if (!effect.HasCstStandardObservation())
                {
                    effect.ActivateStandardObservation();
                }

                CstNumericPlan plan;
                long revision = 0;
                string? toneError = null;
                try
                {
                    // トーン設定に問題がある場合、書き出しは失敗とする。
                    // プレビューは変換計画を作れる場合に限り、警告付きで続ける。
                    plan = CstNumericPlan.Resolve(effect, description.Usage, out revision, out toneError, useFixedStandardColor: true);
                }
                catch (Exception failure) when (failure is ArgumentException or NotSupportedException)
                {
                    var reason = failure.Message.StartsWith("cst-configuration-failure:", StringComparison.Ordinal)
                        ? failure.Message["cst-configuration-failure:".Length..]
                        : failure.Message;

                    effect.RejectCstTone(revision, reason, previewRejected: true);
                    effect.PublishStandardDisplay(reason);
                    throw;
                }

                CstNativeOutput? nextFrame = null;
                try
                {
                    var bounds = CstNativeExecutor.Raster(execution!.Context, input);
                    if (!plan.IsIdentity && bounds.Width > 0 && bounds.Height > 0)
                    {
                        nextFrame = execution.Execute(input, plan);
                    }

                    // 描画グラフに渡せる画像を確定するため、Execute は GPU の変換完了を待つ。
                    graph!.SetInput(0, nextFrame?.Bitmap ?? input, true);
                    // 切り出した変換結果を、元の描画位置に戻す。
                    graph.TransformMatrix = nextFrame is null
                        ? Matrix3x2.Identity
                        : Matrix3x2.CreateTranslation(nextFrame.Left, nextFrame.Top);

                    // currentFrame に移したフレームは、出力の差し替えや解除時に解放する。
                    // 引き渡し前の nextFrame は finally で解放する。
                    var previousFrame = currentFrame;
                    currentFrame = nextFrame;
                    nextFrame = null;
                    previousFrame?.Dispose();

                    if (toneError is null)
                    {
                        effect.AcceptCstTone(revision, null, CstToneState.Encode(plan.Tone));
                    }
                    else
                    {
                        effect.RejectCstTone(revision, toneError, previewRejected: false);
                    }

                    effect.PublishStandardDisplay(toneError);
                    return description.DrawDescription;
                }
                finally
                {
                    nextFrame?.Dispose();
                }
            }
        }

        public void ClearInput()
        {
            lock (gate)
            {
                input = null;
                ReleaseOutput();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                input = null;

                // 解放の途中で失敗しても、残りの資源の解放を試みる。
                // 発生した例外は、最後にまとめて送出する。
                var errors = new List<Exception>();
                foreach (var action in new Action[] { ReleaseOutput, ReleaseGraph, () => execution?.Dispose() })
                {
                    try
                    {
                        action();
                    }
                    catch (Exception error)
                    {
                        errors.Add(error);
                    }
                }

                if (errors.Count != 0)
                {
                    throw new AggregateException("cst-processor-cleanup-failed", errors);
                }
            }
        }

        // CST の経路選択とカラーマネジメントラッパーの接続
        internal Task Completion => execution?.Completion ?? Task.CompletedTask;

        internal ID2D1Image? GetInput()
        {
            lock (gate)
            {
                return input;
            }
        }

        /// <summary>標準経路の更新開始前に、処理経路を切り替えます。</summary>
        /// <param name="value"><see langword="true"/> ならカラーマネジメント経路、<see langword="false"/> なら標準経路です。</param>
        /// <exception cref="InvalidOperationException">標準経路の更新を開始した後に、別の経路へ切り替えようとした場合に発生します。</exception>
        internal void SetManagedRoute(bool value)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (usesManagedRoute == value)
                {
                    return;
                }

                if (hasStartedUpdate)
                {
                    throw new InvalidOperationException("cst-route-fixed-after-execution");
                }

                ReleaseOutput();
                ReleaseGraph();
                execution?.Dispose();
                execution = null;
                usesManagedRoute = value;
            }
        }

        /// <summary>カラーマネジメント側が変換した画像を <see cref="Output"/> から取得できるようにします。</summary>
        /// <param name="image">
        /// カラーマネジメント側から受け取る Direct2D 画像です。設定に成功すると、この処理器が解放を引き受けます。
        /// </param>
        internal void SetManagedOutput(ID2D1Image image)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!usesManagedRoute)
                {
                    throw new InvalidOperationException("cst-managed-output-without-adoption");
                }

                ArgumentNullException.ThrowIfNull(image);
                ClearManagedOutput();
                managedOutput = image;
            }
        }

        internal void ClearManagedOutput()
        {
            lock (gate)
            {
                var held = managedOutput;
                managedOutput = null;
                held?.Dispose();
            }
        }

        internal void ActivateStandard()
        {
            SetManagedRoute(false);
            effect.ActivateStandardObservation();
        }

        private void EnsureGraph()
        {
            execution?.RequireUsable();
            if (graph is not null)
            {
                return;
            }

            execution ??= new(devices.DeviceContext);
            AffineTransform2D? created = null;
            ID2D1Image? image = null;
            try
            {
                created = new(execution.Context)
                {
                    TransformMatrix = Matrix3x2.Identity,
                    InterPolationMode = AffineTransform2DInterpolationMode.NearestNeighbor,
                    BorderMode = BorderMode.Hard
                };

                created.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                image = created.Output;
                graph = created;
                graphOutput = image;
            }
            catch
            {
                image?.Dispose();
                created?.Dispose();
                throw;
            }
        }

        private void ReleaseOutput()
        {
            var errors = new List<Exception>();
            try
            {
                ClearManagedOutput();
            }
            catch (Exception error)
            {
                errors.Add(error);
            }

            try
            {
                graph?.SetInput(0, null, true);
            }
            catch (Exception error)
            {
                errors.Add(error);
            }

            var held = currentFrame;
            currentFrame = null;
            try
            {
                held?.Dispose();
            }
            catch (Exception error)
            {
                errors.Add(error);
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("cst-output-return-failed", errors);
            }
        }

        private void ReleaseGraph()
        {
            var image = graphOutput;
            graphOutput = null;
            var node = graph;
            graph = null;

            var errors = new List<Exception>();
            try
            {
                image?.Dispose();
            }
            catch (Exception error)
            {
                errors.Add(error);
            }

            try
            {
                node?.Dispose();
            }
            catch (Exception error)
            {
                errors.Add(error);
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("cst-graph-return-failed", errors);
            }
        }
    }
}

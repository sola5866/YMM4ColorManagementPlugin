using YukkuriMovieMaker.Project.Items;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    // 標準の先読みタスクに備えて、利用可能なシェーダーを準備する。
    // 画像の復号は、標準ファクトリーが実際に WIC を選んだ時点で始める。
    // パスだけではプロバイダーの選択も原画の取得許可も確定しない。
    internal sealed class NativeInputPreparation(ProjectColorSettings settings,
        ProjectColorDefinitionSnapshot definitions, ColorEncodingPlanCache plans) : IPrefetchPreparation
    {
        internal static Action? BeforePrepareForTests;
        internal static Action<ColorEncodingPlan, EffectProcessingProjection>? PreparedForTests;
        internal static long PreparedStockSubtitleTasksForTests, PreparedStockSubtitleColorsForTests;
        internal static IPrefetchPreparation Capture(IVideoItem item,
            ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions, ColorEncodingPlanCache? plans = null)
            => new NativeInputPreparation(ProjectColorSettingsNormalizer.Clone(settings), definitions, plans ?? new());
        internal static IPrefetchPreparation CaptureStockSubtitleColor(NativeGeneratedInputColors colors, double placementWhiteNits)
            => new StockSubtitleColorPreparation(colors, placementWhiteNits);

        // 標準字幕の入力色は配置白で決まる。HLSL の生成結果は同じ色の前景処理で再利用する。
        // 所有コネクターが先読みを閉じてからキャッシュを破棄する。フレームの状態や画像は保持しない。
        private sealed class StockSubtitleColorPreparation(NativeGeneratedInputColors colors, double placementWhiteNits) : IPrefetchPreparation
        {
            public void Prepare(CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested();
                colors.Prepare(source: null, sdrPlacementWhiteNits: placementWhiteNits, out var created);
                if (created)
                {
                    Interlocked.Increment(ref PreparedStockSubtitleColorsForTests);
                }

                Interlocked.Increment(ref PreparedStockSubtitleTasksForTests);
            }

            public void Dispose()
            {
            }
        }

        public void Prepare(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            BeforePrepareForTests?.Invoke();
            cancellation.ThrowIfCancellationRequested();
            var working = ResolveTimelineColorSpace(settings, definitions, plans);
            cancellation.ThrowIfCancellationRequested();
            EffectProcessingProjection output;
            lock (plans)
            {
                output = EffectProcessingProjection.FromProjectOutput(settings, definitions.View, plans);
            }

            cancellation.ThrowIfCancellationRequested();
            PreparedForTests?.Invoke(working.Plan, output);
            DirectXCanonicalSurfaceCopy.PrepareCopyBytecode(cancellation);
        }
        // 前景でソースを解決するときにも使うキャッシュ。
        // キーには変更されない現在の色設定を使う。先読み対象のフレーム番号や PTS は使わない。
        internal static (ColorEncodingPlan Plan, EffectColorDescription Color) ResolveTimelineColorSpace(
            ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions, ColorEncodingPlanCache plans)
        {
            var working = settings.SelectTimelineColorSpace();
            var kind = working.ReferenceKind == "scene-referred" ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred;
            var white = working.ReferenceWhiteNits;
            var peak = working.NominalPeakNits;
            (ColorEncodingPlan Plan, EffectColorDescription Color) Create()
            {
                var prepared = working.ResolvePrepared(definitions);
                var actual = prepared.FreezeActual(kind);
                return (prepared.Plan, new(actual.Encoding, actual.Pixels, new(kind, white, peak), EffectSignalKind.Other)
                {
                    RgbSemantics = actual.Semantics,
                    FrozenColor = actual
                });
            }
            var selected = working.CaptureEncoding(definitions);
            lock (plans)
            {
                return plans.DescribeWorking(definitions.View, selected, kind, white, peak, Create);
            }
        }
        public void Dispose()
        {
        } // CPU 側の接続、ファイル、ネイティブ資源はこの段階で取得しない。
    }
}

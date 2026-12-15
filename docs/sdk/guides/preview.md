# 外部プレビューで描く

タイムラインの作業色を表示先に合わせて変換し、映像と編集オーバーレイを一回の描画で提示面へ出します。モニターの ICC、HDR・ACM の状態、Windows の SDR 白レベルを調べて変換計画と提示面を選ぶ処理は、外部プレビュー側が担当します。HDR や ACM の scRGB では、線形値 `1.0` が 80 nit に対応します。

## 描画の手順

1. タイムラインと同じ描画環境でセッションを作り、最初の標準 `Update` より前に `session.Attach(timeline)` で接続します。`session.Transforms.CreateGraphTransform()` で表示変換ノードを作り、次の描画でも使います。
2. 標準の `Update` 後に `UseOutput` を呼び、借用中の画像で表示変換ノードを更新します。
3. `RunDraw` 内で、表示変換後の映像とオーバーレイを描きます。`RunDraw` の結果が `Success` の場合に、呼び出し側が提示します。

```csharp
using System;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;

public static class PreviewDrawExample
{
    public static ColorStatus Draw(IColorGraphicsSession session, IColorSourceOutput frames,
        IColorTransformNode monitor, ColorDrawTarget target, ColorTransformPlan displayPlan,
        ColorDrawOptions placement, Action<ID2D1DeviceContext> drawOverlay, Action present,
        ColorConversionConditions conditions = default)
    {
        var status = frames.UseOutput(frame =>
        {
            var converted = monitor.Update(frame.Image, frame.Info, displayPlan, conditions);
            if (converted.Status != ColorStatus.Success)
            {
                return converted.Status;
            }

            return session.RunDraw(target, frame, (draw, source) =>
            {
                draw.DrawImage(source, monitor, placement);
                drawOverlay(draw.DeviceContext);
            });
        });

        if (status == ColorStatus.Success)
        {
            present();
        }

        return status;
    }
}
```

モニター移動などで表示条件が変わった場合は、変換計画や提示面を更新して描き直します。書き出すファイルは、プロジェクトの出力色と Writer の設定に従います。

## 外側の描画ループに参加する

タイムラインの作業色に `Attach` した結果が `IExternalColorDrawing` を実装していれば、描画先の所有者が `BeginDraw` と `EndDraw` を呼ぶ場合にも参加できます。セッションを作ったスレッドと同じデバイスコンテキストで次の順に操作します（アクセス可否は `CheckAccess()` で事前確認できます）。

1. 標準更新後に `OpenExternalDraw(expected)` を呼びます。`expected` は必要な更新 ID です。省略すると最新の更新を借ります。`scope.Timeline` には実キャンバスの画素数、作業色、時刻、出力意図、参照輝度と上流のマッピング結果があります。通常の同期読取りでも `view.Timeline` で参照できます。
2. `scope.UseOutput` の同期コールバックで変換ノードを更新します。ビューを保持したり、コールバック内で再度借りたりしないでください。更新したノードまたは派生画像を `scope.TrackImage` に渡します。線形 BT.2020 が必要なら `DecodeLinearBt2020` で借りられます。
3. 描画先を設定し、外側の `BeginDraw` 後、画像を提出する直前に `scope.BeginSubmission(context)` を呼びます。オーバーレイが例外を投げても `finally` で `EndDraw` し、実際の戻り値を `scope.ReportEndDraw` へ渡します。中間面が必要な場合は `scope.AcquireIntermediateTarget(PixelFormat)`（RGBA16F／RGBA32F、1 スコープにつき 1 枚）で取得でき、中間面やコマンドリストを使う場合は提出ごとにこの組を繰り返します。
4. `scope.Finish()` で借用を閉じます。未提出は `Cancelled`、中間描画だけならその結果で退役します。`Success` の場合に必要に応じて提示します。提示の省略は返却に影響しません。

スコープを `using` で囲んでください。提出後に結果が届かないまま破棄された場合や描画が失敗した場合は、依存資源を隔離します。`TrackRetirement` に登録した処理にも隔離の要否が渡ります。デバイスを失った場合は古い接続を破棄し、新しい描画環境で接続し直します。

標準の `Output` を必要に応じて生成するには、描画ループの所有者がホストの `IColorTimelineUpdates.RegisterPreDrawReader` に登録します（第 4 引数 `prepareLinearDecode` で線形復号の先行準備も指定でき、現在の更新が sRGB かどうかは `IsCurrentSrgb` で確認できます）。対象ソースのすべての標準読取りで、画像を外側の `BeginDraw` より前に用意できる場合だけ `prepare` から `true` を返します。登録を解除するときも、すでに引き受けた更新にはこの保証が必要です。

## 関連ドキュメント・ソース

- [グラフを描くときの寿命と提出の契約](../reference/frame-contract.md#グラフを描くrundraw)
- [外部描画ループの公開契約](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/IExternalColorDrawing.cs) / [更新前読取りの登録](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/IColorTimelineUpdates.cs) / [タイムライン情報](../../../src/YMM4ColorManagementPlugin/PluginApi/ColorTimelineInfo.cs)
- [同梱プレビューの表示経路](../../internals/components/preview.md)

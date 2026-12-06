# 外部プレビューで描く

外部プレビューでは、更新済みのタイムラインから合成済みフレーム（Working RGB）を取得し、モニターの表示条件に合わせた変換結果を提示面へ描画します。

表示先の ICC プロファイル、HDR・ACM の有効状態、Windows の SDR 白レベルを調べて変換計画と提示面を選ぶ処理は、外部プレビュー側が担当します。

## 描画の手順

1. 標準のタイムラインソースと描画コンテキストを使ってセッションを作成し、`TryAttachTimeline` でリーダーを取得します。
2. 標準の `Update` 後に `TryAcquireUpdated(TimelineRgbSpace.Timeline)` を呼び、合成済みフレームを借ります。
3. モニターの表示条件から作った変換計画をフレームへ適用します（HDR・ACM の scRGB では、線形値 `1.0` が 80 nit に対応します）。
4. `ColorDrawScope` に変換結果を `Track` し、提示面へ映像を描いてから編集オーバーレイを描きます。
5. `EndDraw` と `CompleteDraw` が成功したら提示処理へ渡し、GPU 利用の完了を `scope.Completion` で確認します。

```csharp
if (!reader.TryAcquireUpdated(TimelineRgbSpace.Timeline).TryGet(out var timelineLease))
{
    return;
}

using (timelineLease)
{
    if (!transforms.ConvertToColorSpace(timelineLease, displayPlan).TryGet(out var displayLease))
    {
        return;
    }

    using (displayLease)
    using (var scope = session.TryBeginDraw().TryGet(out var s) ? s : null)
    {
        if (scope is null || scope.Track(displayLease) != ColorStatus.Success)
        {
            return;
        }

        deviceContext.BeginDraw();
        deviceContext.DrawImage(displayLease.Frame.Pixels.Image);
        // 続いて編集オーバーレイを描画する
        deviceContext.EndDraw();

        if (scope.CompleteDraw() == ColorStatus.Success)
        {
            // 提示側へ渡し、scope.Completion で GPU 完了を確認する
        }
    }
}
```

> [!NOTE]
> モニター移動などで表示条件が変わった場合は、新しい表示計画で描き直します。なお、書き出しファイルへ渡る色はプレビュー設定ではなく、プロジェクトの出力色と Writer の設定で決まります。

## 関連ドキュメント

- **SDK ガイド**: [借りた画像を描く](frame-access.md#借りた画像を描く)
- **内部仕様（参考）**: [同梱プレビューの表示経路](../../internals/components/preview.md)

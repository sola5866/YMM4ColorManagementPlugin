# 外部の映像エフェクトで画素と色を渡す

YMM4 の映像エフェクトで色情報付きの入力フレームを受け取り、処理後の画像と色を後段へ引き継ぐ手順です。

## 標準更新で色付き出力を発行する

1. YMM4 の標準ファクトリーが返すエフェクトプロセッサに `IColorManagedVideoEffectProcessor` を実装します。
2. プラグイン本体は、標準の `Update` を呼ぶ前に `SetColorManagedInput(ColorEffectUpdate update)` で今回の入力を渡します。
3. 標準の `Update` の中で、`update.Input.Frame` から画素と色を読み取ります。配置先シーンの合成色と SDR 基準白は `update.TimelineColorSpace` と `update.SdrWhiteNits` から取得できます。色変換は自前で行うか、描画セッションから共通変換（`TryGetTransforms()`）を取得して使います。
4. 出力結果を `update.Publish(...)` で 1 回だけ発行し、戻り値の `ColorStatus` を確認します。標準の `Update` が成功すると、採用された結果が後段へ渡されます。
   - 画素と色をそのまま引き継ぐ場合：`update.Publish(update.Input)`
   - 出力画像がない場合：`update.PublishEmpty()`

```csharp
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Player.Video;

public sealed class MyColorEffectProcessor : IColorManagedVideoEffectProcessor
{
    private ColorEffectUpdate? currentUpdate;

    public void SetColorManagedInput(ColorEffectUpdate update)
    {
        currentUpdate = update;
    }

    public DrawDescription Update(EffectDescription effectDescription)
    {
        var update = currentUpdate;
        currentUpdate = null;

        if (update is not null)
        {
            var inputFrame = update.Input.Frame;
            // 必要に応じて inputFrame.Pixels / inputFrame.ColorSpace を使って処理する

            var status = update.Publish(update.Input);
            // status == ColorStatus.Success を確認する
        }

        return effectDescription.DrawDescription;
    }

    // Output / SetInput / ClearInput / Dispose の実装は省略
}
```

## エフェクト列で RGB ICC を扱う

元の RGB 符号値と埋め込み ICC プロファイルをそのまま受け取りたい場合は、`IIccRgbVideoEffectProcessor` を実装します（ICC 非対応のエフェクトには、互換用の sRGB に変換された画像が届きます）。

- **入力の色を判別する**: `update.Input.Frame.Color` は、ICC 付きの場合は `IccRgbFrameColor`（プロファイルと基準白を保持）、数値 RGB の場合は `RgbFrameColor`（`ColorSpace` を保持）になります。
- **プロファイルを生成・表示する**: `IccRgbProfile.TryCreate(bytes)` でバイト列からプロファイルを作成できます。同一プロファイルかどうかの判定は内容で行われ、UI 表示名には `DisplayName` を使います。
- **自作の画像を発行する**: `IFrameColorGraphicsSession.TryAdoptImageWithColor` に画像・画素形式・`FrameColor`・由来・依存フレームを渡して `FrameLease` を取得し、`update.Publish(...)` で発行します。採用が成功した時点で、渡した画像の所有権はプラグイン本体へ移ります。

## 関連ドキュメント・ソース

- **公開型ソース**: [ColorEffectUpdate.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/ColorEffectUpdate.cs)
- **内部仕様（参考）**: [WIC 静止画入力からエフェクト列までの ICC 経路](../../internals/components/wic-image-input.md)

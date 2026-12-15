# 外部の映像エフェクトで画素と色を渡す

YMM4 の標準の映像エフェクトプロセッサに `IColorVideoEffectProcessor` を実装すると、入力の色を受け取り、処理後の画像と色情報を後段に渡せます。

## 標準更新で色付き出力を発行する

1. `InputKinds` に対応する入力色の種類を指定します。標準 `SetInput` で渡される Direct2D 画像を処理に使います。
2. 管理対象の更新では、ホストが標準 `Update` の直前に `ColorContext` を設定します。`Input` に入力画像のメタデータと更新 ID、`DrawingColor` に配置先の合成色、`Conditions` に変換条件が入ります。
3. 標準 `Update` 内で `Output` と `OutputColor` を同じ更新の結果にそろえます。今回の結果を出すまで `OutputColor` は `default` の `Unpublished` にします。文脈が `null` なら標準経路で処理します。

次の例は画素と色を引き継ぐ処理です。`empty` はプロセッサが所有する、初期化・クローズ済みの空のコマンドリストです。

```csharp
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Player.Video;

public sealed class PassThroughColorEffect(ID2D1CommandList empty) : IColorVideoEffectProcessor
{
    private ID2D1Image? input;
    private ColorEffectContext? pending;

    public ColorInputKinds InputKinds =>
        ColorInputKinds.NumericRgb | ColorInputKinds.IccRgb | ColorInputKinds.Unknown;

    public ID2D1Image Output => input ?? empty;
    public ColorOutputInfo OutputColor { get; private set; }
    public ColorEffectContext? ColorContext
    {
        set
        {
            pending = value;
            OutputColor = default;
        }
    }

    public void SetInput(ID2D1Image? image)
    {
        input = image;
        OutputColor = default;
    }

    public DrawDescription Update(EffectDescription description)
    {
        var color = pending;
        pending = null;
        OutputColor = default;
        if (color is { } value)
        {
            OutputColor = input is null ? ColorOutputInfo.Empty : ColorOutputInfo.FromImage(value.Input.ImageInfo);
        }
        return description.DrawDescription;
    }

    public void ClearInput()
    {
        SetInput(null);
        pending = null;
    }

    public void Dispose()
    {
        ClearInput();
        empty.Dispose();
    }
}
```

色を変換する場合は共通ノードを更新し、出力画像に `node.Output`、出力色に変換結果の `ColorImageInfo` を `ColorOutputInfo.FromImage` で設定します。拡張値をクランプした場合は精度保証を見直し、ピークが変わる場合は `ToneOutputPeakNits` を更新または解除します。画素を変えず入力色を再解釈する場合は、標準画像を引き継ぎ、出力情報の `Color` と `Origin` を更新して `ToneOutputPeakNits` と `ReferencePeakNits` を解除（または再解釈後の値へ更新）します。 [変換ノードの使い方](color-transforms.md)

描画なしを発行する場合は `OutputColor = ColorOutputInfo.Empty` と、有効な空の標準 `Output` を返します。透明な画素を持つ有効な画像は `ColorOutputInfo.FromImage` で発行します。

## エフェクト列で RGB ICC を扱う

元の RGB 符号値と埋め込みプロファイルを使う処理では `ColorInputKinds.IccRgb` を宣言します。対応する入力の `Input.ImageInfo.Color` は `IccRgbFrameColor` です。`NumericRgb` を宣言して `IccRgb` を宣言していない処理器には、変換できる ICC 入力を互換 sRGB で渡します。ストレート RGB を 0〜1 に制限してアルファを乗算した画像と、その画像の sRGB 情報が同じ更新に届きます。

プロファイルをバイト列から作るには `IccRgbProfile.TryCreate` を使います。同一プロファイルの判定は内容に基づきます。UI の表示には `DisplayName` を使えます。

## 配置とプレビューの色を設定画面に表示する

エフェクトの設定モデルで `IColorEffectPlacementObserver` を実装すると、再生前から `OnPlacementChanged` で配置先の作業色と出力色、既知の入力色を取得できます。`MayChangeOutput` は後段の入力色に影響する設定を変更したときに true を返します。配置が解除されたら null の通知で表示を消します。

処理器に `IColorEffectPreviewInputSource` を実装し、同じ設定モデルを使う各処理器から共通の `IColorEffectPreviewInputObserver` を返します。成功したプレビュー更新の後に `OnPreviewInputs` が呼ばれます。入力が混在する場合は `Input.Availability` が `Mixed` となり、以前の入力が消えた場合は通知の入力が null になります。配置の改訂番号や更新順を照合し、古い通知で表示を上書きしないようにします。UI の更新は必要に応じて描画スレッドから転送してください。[配置・入力の通知型](../../../src/YMM4ColorManagementPlugin/PluginApi/ColorEffectObservation.cs)

描画時はその更新の `ColorEffectContext` を使います。`ProjectOutput` は納品色、`TimelineHdrTargetPeakNits` は作業するタイムラインの HDR 目標です。`InputSdrWhiteNits` と `InputReferencePeakNits` は上流の基準白と参照ピークを表します。画像ごとの参照ピークは `ColorImageInfo.ReferencePeakNits` で後段へ渡せます。トーンマッピング後のピークは `ToneOutputPeakNits` で区別します。輝度の単位は nit で、不明な値は null です。

## 関連ドキュメント・ソース

- [映像エフェクトと画像出力の公開型](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/IColorVideoEffectProcessor.cs)
- [WIC 静止画入力からエフェクト列までの ICC 経路](../../internals/components/wic-image-input.md)

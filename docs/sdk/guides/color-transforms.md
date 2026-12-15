# 共通のカラースペース変換を使う

`session.Transforms.CreateGraphTransform()` で変換ノードを作り、画像を処理するたびに `Update` で入力と変換条件を渡します。`ColorTransformPlan` では変換先の色、トーン・色域マッピング、必要な場合に入力の再解釈を指定します。

## 数値 RGB の画像を変換する

同じノードは次の更新でも使えます。標準の映像エフェクトから出力する場合は、更新が成功したノードの `Output` を標準 `Output` として発行し、返った `ColorImageInfo` を `ColorOutputInfo.FromImage` で `OutputColor` に設定します。プレビューでは、元のグラフとノードを一緒に `RunDraw` で描きます。

```csharp
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;

public static class TransformExample
{
    public static ColorResult<ColorImageInfo> Update(IColorTransformNode node,
        scoped ColorGraphView input, ColorSpace target, ColorMapping? mapping = null,
        ColorConversionConditions conditions = default)
    {
        var plan = new ColorTransformPlan(new RgbFrameColor(target), mapping);
        return node.Update(input.Image, input.Info, plan, conditions);
    }
}
```

`Output` の COM ポインターは固定されます。出力画素を評価できる区間は、成功した `Update` の後から次の変更が始まるまでです。入力との接続を外すときは `ClearInput()`、ノードを使い終わったら `Dispose()` を呼びます。YMM4 互換の HLG・PQ トーンマッピングや、相対白の入出力で絶対輝度が必要な変換（相対↔絶対変換、トーンマッピング、`GamutPeakNits` を指定した色域マッピング）では `ColorConversionConditions.SdrWhiteNits` に基準となる SDR 白を指定します。不足している場合は `ColorStatus.MissingConditions` が返ります。

### 数値を検証しながらマッピングを指定する

編集値を受け取るときは `ToneMapping.TryMobius`、`ToneMapping.TryRgbClip`、`GamutMapping.TryLuminancePreservingSoftCompression` を使えます。範囲外の値、NaN、無限大を渡すと、`Status` は `Unsupported`、`Detail` は最初に該当した引数名になります。従来の `Mobius`、`RgbClip`、`LuminancePreservingSoftCompression` は引き続き不正な引数に対して `ArgumentOutOfRangeException` を送出します。

上の `TransformExample` に次のメソッドを追加すると、入力値の検証から画像の更新までを同じ結果型で扱えます。

```csharp
public static ColorResult<ColorImageInfo> UpdateMobius(IColorTransformNode node,
    scoped ColorGraphView input, ColorSpace target, double inputPeakNits, double outputPeakNits)
{
    var result = ToneMapping.TryMobius(inputPeakNits, outputPeakNits,
        kneeNits: 0, exposureEv: 0, highlightSaturationPercent: 50);
    if (!result.TryGet(out var tone))
    {
        return ColorResult<ColorImageInfo>.FromStatus(result.Status, result.Detail);
    }

    return Update(node, input, target, new ColorMapping(tone, GamutMapping.RgbClip),
        new ColorConversionConditions(SdrWhiteNits: 100));
}
```

Mobius の入力ピークに露出倍率（2 の露出 EV 乗）を掛け、次の順で処理を決めます。GPU の FP32 に丸めたときに境界が一致する場合も同じ扱いです。

| 条件 | 線形 RGB への処理 |
| --- | --- |
| 出力ピークが 0 nit | アルファを保って黒にする。 |
| 露出補正後の入力ピークが出力ピーク以下 | 露出だけを適用する。 |
| ニーが出力ピーク以上 | 明部を上限でクリップする。露出とハイライトの彩度設定も反映する。 |
| その他 | ニーから上を Mobius 曲線で圧縮する。 |

色域マッピングでは明示した `GamutPeakNits` を優先します。省略した場合、露出補正だけなら上限を設けず、`ToneOutputPeakNits` は `null` になります。圧縮・クリップ時は今回の出力ピークを使います。トーン処理を指定しない場合は入力のトーン処理後のピークを継承できます。

生成に成功しても GPU で必要な係数を表現できない場合は `Update` が `Unsupported` を返します。結果を確認し、成功した更新の画像だけを使ってください。

### 用途別のメソッド

| メソッド | 用途 |
| --- | --- |
| `IColorTransformNode.Update` | 色を変換する遅延評価グラフを更新する。 |
| `session.Materialize` | 指定形式と論理範囲の独立した GPU 面を作る。必要に応じて色変換計画を渡す。 |
| `session.RenderBitmap` | 指定形式の画像を CPU へ読み戻す。必要に応じて色変換計画と背景を指定する。 |

## RGB ICC を含む画像を変換する

`ColorTransformPlan.Target` に `RgbFrameColor` または `IccRgbFrameColor` を指定します。入力定義は通常 `ColorGraphInfo.ImageInfo.Color` を使います。入力符号値を別の色定義で解釈してから変換するには `InterpretInputAs` を指定します。

ICC 変換は相対的測色（Relative Colorimetric）です。変換できるプロファイルと方向には制限があり、対象外の場合は `Unsupported` が返ります。入力色が不明で再解釈の指定も無い場合は `UnknownColor` が返ります。

共通グラフは対応する行列・TRC 型 RGB ICC のチャンネル別伝達曲線を復号し、線形 BT.2020 を経由して指定色へ変換します。FP32 上の負値や 1 を超える値は、設定したマッピングに従います。入力 LUT を持つ RGB ICC は原画として受け渡せる場合があり、共通グラフでの変換可否は `Update` の結果で確認します。

## 関連ドキュメント・ソース

- [外部プレビューのコード例](preview.md)
- [色と画素の契約](../reference/color-and-pixel-contract.md)
- [変換ノードの公開型](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/IColorTransformNode.cs)
- [色変換計画と画素情報の値型](../../../src/YMM4ColorManagementPlugin/PluginApi/ColorGraphContracts.cs)

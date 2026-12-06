# 共通のカラースペース変換を使う

描画セッションの `TryGetTransforms()` から共通の色変換サービス（`IColorTransforms`）を取得し、GPU 上でのカラースペース変換や CPU 読み取り用の変換を実行できます。

## 数値 RGB の画像を変換する

`ColorConversionPlan.ForImage` で目標のカラースペース・マッピング・画素形式・アルファモードを指定し、`ConvertToColorSpace` に渡します。

```csharp
if (!session.TryGetTransforms().TryGet(out var transforms))
{
    return;
}

var plan = ColorConversionPlan.ForImage(targetColorSpace);
var convertedResult = transforms.ConvertToColorSpace(inputLease, plan);
if (convertedResult.TryGet(out var convertedLease))
{
    using (convertedLease)
    {
        // 変換後のフレームを使う
    }
}
```

### 用途別のメソッド

| メソッド | 用途 |
| --- | --- |
| `ConvertToColorSpace` | `ColorSpace` または `ColorConversionPlan` に従って GPU 画像を変換し、新しい `FrameLease` を返す。 |
| `ConvertToBitmap` | `BitmapConversionPlan` に従って変換し、CPU から読み取れる `ColorManagedBitmap` を返す。 |
| `ConvertPrimaries` | 線形・ストレート FP32 画像の原色だけを変換する。 |
| `ApplyToneMapping` | トーンマッピングを適用する。 |
| `ApplyGamutMapping` | 色域マッピングを適用する。 |

> [!NOTE]
> YMM4 互換の HLG・PQ トーンマッピングを使う場合は、`ColorConversionConditions` で基準となる SDR 白を指定してください。

## RGB ICC を含む画像を変換する

RGB ICC プロファイルを含む変換を行う場合は、取得したサービスが `IFrameColorTransforms` を実装していることを確認し、`FrameColorConversionPlan.ForImage` で変換先を指定します。

```csharp
if (transforms is IFrameColorTransforms frameTransforms)
{
    var plan = FrameColorConversionPlan.ForImage(targetFrameColor);
    var result = frameTransforms.ConvertToColorSpace(inputLease, plan);
    // 非対応の方向では result.Status == ColorStatus.Unsupported と Detail が返る
}
```

- ICC 変換では**相対的測色（Relative Colorimetric）インテント**が使われます。
- 指定した方向の変換が利用できない場合は、`ColorStatus.Unsupported` と理由（`Detail`）が返ります。プロファイルの受け渡し可否と変換可否は個別に確認してください。

## 関連ソース

- [PublicRgbImageExecution.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Transforms/PublicRgbImageExecution.cs)（公開の変換契約）

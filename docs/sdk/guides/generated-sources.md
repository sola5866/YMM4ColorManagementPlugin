# 生成画像に色情報を付ける

図形・立ち絵・外部文字・ブラシ・場面切り替えなどの外部プラグインが、生成した画像の色情報を後段へ伝えたり、親の描画色を受け取ったりするためのインターフェースです。

## 生成画像と描画色の通知

実装するプラグインの種別に応じて、次のインターフェースを使います。

| 対象プラグイン | 実装するインターフェース / メソッド | 役割とルール |
| --- | --- | --- |
| **図形・立ち絵・外部文字** | `IColorGeneratedSource.ColorOutputs` | 標準の `Update` が返した画像と、同じ画素・色を表す `FrameLease` を `GeneratedColorOutput` で組にして返します（外部文字では `ISource.Outputs` の標準画像と対応付けます）。各借用は次の更新まで保持してください。画像を生成しなかった場合は 0 件、全面透明でも画像を生成した場合は 1 件を返します。 |
| **ブラシ** | `IColorBrushSource.SetDrawingColorSpace` / `DrawingFrame` | 標準ブラシの更新前に、親の描画色（`SceneDrawingColor`）を受け取ります。`DrawingFrame` を返すブラシでは、親が採用した `FrameLease` を描画完了まで保持します。 |
| **ブラシを組み込むプロセッサ** | `IColorGraphicsSession.SetBrushTarget` | YMM4 のブラシラッパー（`IBrushSource`）と描画先の色（`SceneDrawingColor`）を指定します。 |
| **場面切り替え（トランジション）** | `IColorTransitionSource.SetWorkingColorSpace` | 前後の枝をそろえた親の作業色（`SceneDrawingColor`）を、更新前に受け取ります。 |

### 実装イメージ

```csharp
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;

// 図形・立ち絵・外部文字などで色付き出力を返す例
public sealed class MyShapeSource : IColorGeneratedSource
{
    private readonly List<GeneratedColorOutput> outputs = [];

    public IReadOnlyList<GeneratedColorOutput> ColorOutputs => outputs;

    // 標準の Update 内で、前回分の FrameLease を解放してから新しい出力を登録する
}

// 場面切り替えで作業色を受け取る例
public sealed class MyTransitionSource : IColorTransitionSource
{
    private SceneDrawingColor workingColor;

    public void SetWorkingColorSpace(SceneDrawingColor target)
    {
        workingColor = target;
    }
}
```

## 関連ソース

- [IColorSceneSources.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Frames/IColorSceneSources.cs)（描画色と生成画像の公開型）

# 色と画素の契約

公開 SDK とプラグイン内部で受け渡す色定義・画素形式・アルファ・拡張符号値の共通仕様です。

## 基本用語

| 用語 | 意味 |
| --- | --- |
| 原色・白色点 | RGB の 3 成分が表す色と無彩色の基準です。同じ RGB 数値でも原色が違えば実際の色が変わります。 |
| 伝達関数 | RGB 符号値と線形光の量の対応関係です。たとえば符号値 `0.5` が何 nit に当たるかは、伝達関数と白の定義で決まります。 |
| 相対白・絶対輝度 | 相対白は基準となる白に対する比、絶対輝度は nit（cd/m²）で表す明るさです。相対白の入力には配置する白輝度が必要です。 |
| FP32・FP16・BGRA8 | FP32 / FP16 は 1 成分あたりの浮動小数点精度で、負値や 1 を超える値も表せます。BGRA8 は青・緑・赤・アルファを各 8 ビットで格納する形式です（正規化面では 0〜1 を整数 0〜255 で表現）。 |
| 乗算済みアルファ | RGB に不透明度が掛けられた表現です（例：不透明時に赤 = 1 の色は、アルファ 0.5 では赤 = 0.5 として保持）。変換後も RGB とアルファの対応を保ちます。 |
| Working RGB | タイムラインカラースペースで表した合成用の RGB です。公開 SDK では `TimelineRgbSpace.Timeline` で取得できます。なお、FP32 という精度だけから原色や線形・非線形の別は決まりません。 |

## 色定義と画素を一緒に扱う

グラフと所有面の `Info.ImageInfo` が、画素に対応する色とアルファの意味を表します。`Color` は不明な場合に `null` になります。`Origin` で既知の定義、仮定した定義、定義不明を判別できます。

- **数値 RGB（`RgbFrameColor`）**: 原色・伝達関数・輝度の定義を持ちます。
- **RGB ICC（`IccRgbFrameColor`）**: ICC プロファイルと基準白を持ちます。

色定義と更新 ID は発行前に確定します。`Precision` はグラフが保証する描画精度、`ReferencePeakNits` は参照ピーク、`ToneOutputPeakNits` はトーンマッピング後のピークです。いずれも不明なら `null` です。格納した画素形式と物理画素数は GPU 面や CPU ビットマップの `Description` で確認します。

Direct2D のグラフは乗算済みまたは不透明な画像を扱います。アルファが 0 の RGB まで保持するストレートの生画素は、該当する形式の所有面を `Materialize` または `RenderBitmap` に直接渡して扱います。

### 入力から表示までの色変換のタイミング

- **動画入力**: YCbCr のレンジ展開と RGB 再構成を入力段階で行います。素材の RGB 符号値を FP32 で保持できるため、伝達関数の復号やプロジェクト白への配置を後段で 1 回ずつ適用できます。
- **静止画の RGB ICC**: 対応するエフェクトまで元の画素と一緒に運び、必要な段階で変換します。
- **モニターの ICC**: タイムライン合成後のプレビューが表示用に適用します。

## プレビューと配信用画素

出力先ごとの画素と色空間の扱いは次のとおりです。

| 出力先 | 画素の扱い |
| --- | --- |
| 標準プレビュー・標準タイムライン画像 | 合成後の Working RGB の成分を BGRA8 へ量子化します（標準画像のアルファと所有者は[フレームとGPU資源の寿命](../../internals/architecture/frame-lifetime.md)を参照）。 |
| HDR 表示・SDR の ACM 表示 | Working RGB を復号し、表示側の白・輝度条件に合わせて FP16 scRGB ターゲットへ渡します。 |
| SDR の ICC 表示 | モニターの ICC に合わせて変換し、BGRA8 の表示ターゲットへ渡します。 |
| カラーマネジメント対応 FFmpeg Writer | プラグイン本体が Working RGB をプロジェクト出力色の FP32 RGB へ変換して渡します。Writer は受け取った画素を記録色・サイズ・行列・クロマ形式・整数レンジにそろえ、実際に生成した画素に対応する色タグを書き込みます。 |
| 標準 Writer | プロジェクト出力 RGB を標準 BGRA8 へ量子化して渡します。コンテナーの色タグとコーデックは受け取る Writer が管理します。 |

> [!NOTE]
> **整数 YCbCr 形式を扱うときの注意点**  
> たとえば 10 ビットの limited-range YCbCr では黒は `Y = 64`、無彩色の `Cb`・`Cr` は `512` です（full-range なら黒は `Y = 0`）。また P010 は上位 10 ビットにコード値を置くため、各 16 ビット要素の下位 6 ビットは `0` になります。画素形式を扱う際は、タグだけでなく実際の平面配置と数値を確認してください。

## 出力 RGB の拡張符号値

プラグイン本体はプロジェクト出力色の FP32 RGB を、有限の負値や 1 を超える値も含めてそのまま渡します。乗算済み画素はアルファが正のときに RGB をアルファで割って符号値を読み取り、アルファが 0 の画素は透明として扱います。記録時のマッピング・画素形式・色タグは Writer が決定します。

### PQ

- 公称範囲は ST 2084 で復号し、符号値 `0` は `0 nit` です。
- 負値は同じ大きさの正値を復号して符号を反転します。
- $|e| > 1$ の範囲は次の式で延長します（符号化時は逆算します）。

$$L = \operatorname{sign}(e) \times 10000 \times \left(1 + \frac{|e| - 1}{0.10466623306274414}\right) \text{ [nit]}$$

### HLG

- 公称範囲は参照逆 OETF を使い、負値は符号を反転します。
- $|e| > 1$ では $e = 1$ の復号値とその点での傾きで一次延長します。
- 復号したシーン線形 RGB を $s$、公称ピークを $P$、システムガンマを $\gamma$、BT.2020 の輝度係数を $w = (0.2627, 0.6780, 0.0593)$ とすると、表示輝度 $L$（黒は 0 nit）および逆変換は次の式で計算します。

$$L = P \cdot s \cdot \bigl(w \cdot |s|\bigr)^{\gamma - 1}$$

$$q = \frac{L}{P}, \qquad s = q \cdot \bigl(w \cdot |q|\bigr)^{1/\gamma - 1}$$

逆変換で $s$ を求めたあと、符号値へ戻します。

## 関連ドキュメント・ソース

- **SDK ガイド**: [フレームの取得と借用](../guides/frame-access.md) / [フレームの契約](frame-contract.md)
- **内部仕様（参考）**: [WIC 静止画入力の ICC 経路](../../internals/components/wic-image-input.md) / [プレビューの表示変換](../../internals/components/preview.md)
- **定義・実装ソース**:
  - [pq.json](../../../src/YMM4ColorManagementPlugin/ColorModel/Presets/v1/transfers/pq.json)（PQ の定義）
  - [hlg.json](../../../src/YMM4ColorManagementPlugin/ColorModel/Presets/v1/transfers/hlg.json)（HLG の定義）
  - [ScalarEncodingHlsl.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX.Runtime/ShaderGeneration/ScalarEncodingHlsl.cs)（GPU の HDR 変換）

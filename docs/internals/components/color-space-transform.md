# カラースペース変換エフェクト（CST）

CST は、エフェクト列の指定位置で入力 RGB を別の色表現へ変換し、後段へ渡す映像エフェクトです。たとえば動画アイテムだけに PQ から SDR へのトーンマッピングを掛け、上に重ねた PNG ロゴは元の明るさのまま合成できます。

数値欄の UI 操作（継承値表示・自動／手動切替・確定方法）は[カラースペース変換（ユーザーガイド）](../../user-guide/color-space-transform.md#基準白などの数値欄を編集する)を参照してください。

## 入力から出力までの処理順

1. **入力を解釈する**: ［入力を継承］では直前の段が渡した色を使います（RGB ICC 継承時は［色域］と［伝達関数］の両欄にプロファイル名を表示）。手動指定では、その位置に届いた RGB を選んだ原色・伝達関数として解釈します（動画ファイルの色タグ自体は書き換えません）。
2. **線形値へ戻して変換する**: 数値 RGB は入力伝達関数を復号し、ICC 付き RGB は線形 BT.2020 の FP32 へ変換します。相対白・絶対輝度・線形値の単位を計画へ反映し、指定されたトーンマッピングと色域マッピングを適用します（両方を無効にしても、入出力の原色や伝達関数が違えば RGB 数値は変化します）。
3. **出力色で符号化する**: ［タイムラインに合わせる］ならその更新のタイムラインカラースペース、手動指定なら選んだ出力色へ符号化し、乗算済みアルファの意味を保ったまま出力色を付与します。
4. **次の段へ渡す**: カラーマネジメント接続時に 1 段目が PQ → sRGB へ変換すると、2 段目の自動入力は sRGB を受け取ります。タイムラインカラースペースが別であれば、エフェクト列の末尾で合成に必要な変換が行われます。

## 本体とカラーマネジメントアダプターの分担

配布アセンブリは `YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.dll` で、エフェクト型と `Settings` の保存形式を引き継ぎます。同梱 CST アダプターも同じ DLL に埋め込まれており、Managed 配布ではプラグイン本体が取り出して使います（外部エフェクト向けの公開契約は[外部の映像エフェクトで画素と色を渡す](../../sdk/guides/video-effects.md)を参照）。

- `Planning/`: 入力の継承・上書き、出力色、トーン／色域マッピング、LUT の計画を選択
- `Settings/`・`Settings/Serialization/`: 編集値と保存用選択肢を管理
- `PropertyEditors/`: 継承値と警告の表示を担当
- **実行経路の分担**: カラーマネジメント接続時はアダプターが本体の計画を共通 GPU 処理で実行し、単体利用時は本体の標準 GPU 処理を実行する

### ライフサイクルごとの動作

| 時点 | 本体・アダプター・プラグイン本体の動作 |
| --- | --- |
| 生成 | YMM4 の `CreateVideoEffect` で本体が標準プロセッサを作る。管理配置ではプラグイン本体が `IColorManagedVideoEffectPlacementAdapter` を選んで標準プロセッサを渡す。管理経路は共通変換を必要とし、無効構成で高精度処理を要求すると開始時に `cst-fp32-shared-transform-unavailable` を返す。 |
| 配置・設定変更 | CST は配置通知に対応しているため `NotifyPlacement` で配置とプロジェクト情報を受け取る（非対応アダプターには `NotifyProjectColorContext` を呼ぶ）。配置・タイムラインカラースペース・白を編集欄表示に使い、変換にはその更新で実際に届いた入力色を使う。 |
| フレームを受け取る更新 | `BeginUpdate` で条件と入力フレーム取得手段を受け取り、標準 `Update` 内で入力取得と変換を実行。更新後に本体が `TakeOutput` で色定義付き出力を受け取る。 |
| 描画グラフへの直接組込み | 入力色を継承し、トーン／色域マッピング等が不要でグラフ化できる場合は、`PrepareGraphConversion` で計画を受け `BeginGraphConversion` の範囲で標準更新と `Output` 取得を行う。点演算を `DescribePointMapping` で宣言できる場合は連続する画素変換を統合できる。 |
| 単体使用 | 入出力とも BT.709 原色・D65・sRGB・基準白 100 nit で処理する。［入力を継承］と［タイムラインに合わせる］はオン固定でロックされ、トーン／色域マッピングのみ調整可能（保存済みの手動指定はカラーマネジメント構成で開き直すと再利用可能）。 |

### 主なトーンマッピングとシーン設定の参照例

- **［YMM4互換（PQ）］**: PQ の 10,000 nit ピーク白を、管理接続時は配置先シーンの SDR 基準白、単体時は 100 nit へマッピングします。
- **HDR への自動マッピング（［タイムラインに合わせる］時）**: 同じシーンの［HDR目標ピーク輝度］を参照します。
- **シーンアイテムの入力継承**: 参照先シーンの合成結果から入力色を取得します。

## 関連ドキュメント・ソース

- **関連ドキュメント**:
  - [プロジェクトのカラースペース設定](../../user-guide/project-color-settings.md)
  - [CST 設定の保存例](../formats/cst-settings.md)
- **関連ソース**:
  - [CstManagedPlan.cs](../../../src/YMM4ColorManagementPlugin/VideoEffect/ColorSpaceTransform/Planning/CstManagedPlan.cs)（本体の変換計画）
  - [ColorSpaceTransformStandardProcessor.cs](../../../src/YMM4ColorManagementPlugin/VideoEffect/ColorSpaceTransform/Processing/ColorSpaceTransformStandardProcessor.cs)（本体の標準処理）
  - [ColorSpaceTransformFeature.cs](../../../src/YMM4ColorManagementPlugin/VideoEffect/ColorSpaceTransform/ColorManagement/Adapter/ColorSpaceTransformFeature.cs)（カラーマネジメントプロセッサの生成）
  - [ColorSpaceTransformVideoEffectProcessor.cs](../../../src/YMM4ColorManagementPlugin/VideoEffect/ColorSpaceTransform/ColorManagement/Adapter/Processing/ColorSpaceTransformVideoEffectProcessor.cs)（各更新の処理）

# カラースペース変換エフェクト（CST）

CST は、エフェクト列の指定位置で入力 RGB を別の色表現へ変換し、後段へ渡す映像エフェクトです。たとえば動画アイテムだけに PQ から SDR へのトーンマッピングを掛け、上に重ねた PNG ロゴは元の明るさのまま合成できます。

数値欄の UI 操作（継承値表示・自動／手動切替・確定方法）は[カラースペース変換（ユーザーガイド）](../../user-guide/color-space-transform.md#基準白などの数値欄を編集する)を参照してください。

## 入力から出力までの処理順

1. **入力を解釈する**: ［入力を継承］では直前の段が渡した色を使います（RGB ICC 継承時は［色域］と［伝達関数］の両欄にプロファイル名を表示）。手動指定では、その位置に届いた RGB を選んだ原色・伝達関数として解釈します（動画ファイルの色タグ自体は書き換えません）。
2. **線形値へ戻して変換する**: 数値 RGB は入力伝達関数を復号し、対応する行列・TRC 型 RGB ICC はチャンネル別の曲線と行列から線形 BT.2020 の FP32 へ変換します。元の輝度定義とアルファを引き継ぎ、指定されたトーンマッピングと色域マッピングに従って出力色の符号値を求めます。RGB ICC の入力 LUT は原画の受付と共通変換の対応範囲が異なり、変換の対象外では `Unsupported` が返ります。
3. **出力色で符号化する**: ［タイムラインに合わせる］ならその更新のタイムラインカラースペース、手動指定なら選んだ出力色へ符号化し、乗算済みアルファの意味を保ったまま出力色を付与します。
4. **次の段へ渡す**: カラーマネジメント接続時に 1 段目が PQ → sRGB へ変換すると、2 段目の自動入力は sRGB を受け取ります。タイムラインカラースペースが別であれば、エフェクト列の末尾で合成に必要な変換が行われます。

## 公開 SDK との接続

`YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.dll` は、映像エフェクトとして CST だけを提供します。トーンマッピングと色域マッピングは CST の設定項目です。CST は[映像エフェクトの公開契約](../../sdk/guides/video-effects.md)を使います。設定変更時に前の計画を破棄し、描画中は同じ改訂の設定とトーンの受理結果を使います。

| 時点 | CST とホストの動作 |
| --- | --- |
| 生成 | YMM4 の `CreateVideoEffect` で [IColorVideoEffectProcessor の実装](../../../src/YMM4ColorManagementPlugin/VideoEffect/ColorSpaceTransform/Processing/ColorSpaceTransformVideoEffectProcessor.cs)を返す。ホストがない場合は標準の処理を有効にする。 |
| 配置・設定変更 | `OnPlacementChanged` で配置先と既知の入力色を受け取り、設定画面に反映する。配置解除時は観測値を消す。 |
| 更新 | `ColorContext` の入力と配置先に合わせて [CstGraphPlan](../../../src/YMM4ColorManagementPlugin/VideoEffect/ColorSpaceTransform/Planning/CstGraphPlan.cs) を作り、共通変換ノードを更新する。同じ更新の `Output` と `OutputColor` を発行する。共通変換が無効な場合は `cst-fp32-shared-transform-unavailable` で停止する。 |
| プレビュー完了 | 成功した更新の入力色と素材の情報を設定画面に反映する。複数配置の入力が異なるときは「混在」を表示する。 |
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
  - [CstManagedPlan.cs](../../../src/YMM4ColorManagementPlugin/VideoEffect/ColorSpaceTransform/Planning/CstManagedPlan.cs)（管理接続時の変換計画）
  - [ColorSpaceTransformStandardProcessor.cs](../../../src/YMM4ColorManagementPlugin/VideoEffect/ColorSpaceTransform/Processing/ColorSpaceTransformStandardProcessor.cs)（単体・標準経路の処理）
  - [CstProcessorConnection.cs](../../../src/YMM4ColorManagementPlugin/VideoEffect/ColorSpaceTransform/Connection/CstProcessorConnection.cs)（カラーマネジメントプロセッサの生成）
  - [ColorSpaceTransformVideoEffectProcessor.cs](../../../src/YMM4ColorManagementPlugin/VideoEffect/ColorSpaceTransform/Processing/ColorSpaceTransformVideoEffectProcessor.cs)（各更新の処理）

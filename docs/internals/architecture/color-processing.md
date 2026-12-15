# カラースペース処理の仕組み

色変換は「条件の決定 → 数値計画へのコンパイル → GPU 画素処理の実行」の 3 段階に責務を分離しています。素材・エフェクト・合成・表示・書き出しのどこで変換を行うかは、それぞれの入口が決定します。

## 3 段階の役割分担

| 段階 | 担当と処理内容 |
| --- | --- |
| 1. 変換条件を決める | CST は入力の継承・手動指定・出力色・トーン／色域マッピングを選ぶ。合成はシーン設定、プレビューはモニター条件、FFmpeg 出力は記録用条件を参照する。 |
| 2. 色定義を数値計画にする | `ColorModel` が原色・白色点・伝達関数・輝度の意味を解決し、`ColorEncodingCompiler` が数値 RGB の定義を処理可能な計画へコンパイルする。 |
| 3. 画素変換を実行する | `Rendering.DirectX.Runtime` が計画に従って GPU 処理を実行する。数値 RGB では計画からシェーダーを組み立て、ICC を含む変換ではプロファイルと変換方向に対応する経路を選ぶ。 |

## エフェクトと合成での扱い

- **CST 内の処理**: 入力伝達関数の復号、指定されたトーン／色域マッピング、出力符号化を FP32 処理でつなぎます。変換計画には相対白の配置・絶対輝度・線形値の単位も含めます。乗算済みアルファは変換後も RGB と対応させ、アルファが透明または微小な場合も所定の画素処理を適用します。
- **合成後の扱い**: タイムラインの Working RGB は選択された合成用カラースペースの値であり、描画後の同じ合成結果から表示用・記録用の各条件へ渡されます。

## 関連ドキュメント・ソース

- **関連ドキュメント**:
  - [色と画素の契約](../../sdk/reference/color-and-pixel-contract.md)
  - [共通のカラースペース変換を使う（公開 SDK）](../../sdk/guides/color-transforms.md)
  - [タイムライン合成](timeline-composition.md) / [フレームと GPU 資源の寿命](frame-lifetime.md)
  - [カラースペース変換エフェクト（CST）](../components/color-space-transform.md)
- **関連ソース**:
  - [ColorEncodingCompiler.cs](../../../src/YMM4ColorManagementPlugin/ColorModel/Compilation/ColorEncodingCompiler.cs)（色定義のコンパイル入口）
  - [ColorEncodingGpuProgramBuilder.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX.Runtime/ShaderGeneration/ColorEncodingGpuProgramBuilder.cs)（GPU プログラム生成）

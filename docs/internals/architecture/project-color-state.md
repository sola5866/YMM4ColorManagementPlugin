# プロジェクトとシーンの設定

カラースペース設定は、**ツールで編集中の値**・**プロジェクトに適用済みの値**・**今回の描画／書き出しが参照する確定スナップショット**の 3 段階で管理されます。処理開始時に対象シーンの設定をスナップショットとして確定することで、処理の途中で UI 編集が入っても一貫した条件で画素を扱えます。

## 各段階の所有者と処理

| 段階 | 所有者と処理 |
| --- | --- |
| 編集（下書き） | `ProjectColorSettingsEditContext` が、開いたプロジェクトの確定値から下書きを作る。シーンを切り替えても下書きを保持し、［適用］で対象シーンと設定値を照合して変更を 1 つの Undo／Redo 操作として登録する。 |
| 適用済みの状態 | `ProjectColorPolicyStore` がプロジェクトごとの設定を保持する。明示設定のあるシーンにはその設定を使い、個別設定がないシーンにはプロジェクトの基準設定を使う。 |
| 描画・書き出し | 適用済み設定から `ProjectColorOperationSnapshot` を取得する。子シーンの更新は同じプロジェクトのスナップショットから子の設定を解決する。書き出しは開始時点のシーンと出力意図を使う。 |
| 保存・再読込み | `Ymm4ProjectAdapter` が保存時点の設定を取得し、`ProjectToolStateCodec` が YMM4 のツール状態へ読み書きする。 |

## 新規プロジェクト用設定の保持

新規プロジェクト作成時のために記憶するシーン設定は、YMM4 の標準設定機構を使う `NewProjectColorSettings` が独立して保持します。開いているプロジェクトの適用済み設定やプロジェクトファイルの内容とは所有者が分かれています。

## 関連ドキュメント・ソース

- **関連ドキュメント**:
  - [プロジェクトのカラースペース設定（ユーザーガイド）](../../user-guide/project-color-settings.md)
  - [プロジェクト色設定の保存形式](../formats/project-color-settings.md)
- **関連ソース**:
  - [ProjectColorSettingsEditContext.cs](../../../src/YMM4ColorManagementPlugin/Integration/Tools/ProjectColorSettings/ProjectColorSettingsEditContext.cs)（編集コンテキスト）
  - [ProjectColorPolicyStore.cs](../../../src/YMM4ColorManagementPlugin/ColorPipeline/Projects/ProjectColorPolicyStore.cs)（設定の所有者）
  - [ProjectColorOperationSnapshot.cs](../../../src/YMM4ColorManagementPlugin/ColorPipeline/Projects/ProjectColorOperationSnapshot.cs)（処理時のスナップショット）
  - [NewProjectColorSettings.cs](../../../src/YMM4ColorManagementPlugin/Integration/Settings/NewProjectColorSettings.cs)（新規プロジェクト用の設定）

# プロジェクト色設定の保存形式

［プロジェクトのカラースペース設定］の適用値は、YMM4 のツール状態 `YMM4ColorManagement.ProjectColor` に `SchemaVersion: 1` の JSON として保存されます。

## 保存構造と JSON 例

- `DefaultScene`: プロジェクトの基準設定（個別設定がないシーンで使われる設定）。別環境で開いた場合もここから色を解決します。
- `Scenes`: シーンごとの明示設定。キーはハイフン付き GUID（YMM4 のシーン ID）です。削除済みシーンの設定は保存から外れますが、Undo で同じ実体が戻ると設定も復元されます。

```json
{
  "SchemaVersion": 1,
  "DefaultScene": {
    "Output": { "GamutId": "bt709-d65", "TransferId": "gamma24" },
    "Timeline": { "Mode": "FollowOutput" },
    "Background": { "Mode": "FollowTimeline" },
    "SdrPlacementWhiteNits": 100,
    "HdrTargetPeakNits": 1000
  },
  "Scenes": {
    "00000000-0000-0000-0000-000000000001": {
      "Output": { "GamutId": "bt2020-d65", "TransferId": "pq" },
      "Timeline": {
        "Mode": "Explicit",
        "Color": { "GamutId": "bt2020-d65", "TransferId": "linear" }
      },
      "Background": { "Mode": "FollowTimeline" },
      "SdrPlacementWhiteNits": 203,
      "HdrTargetPeakNits": 1000
    }
  }
}
```

### シーン設定のキー一覧

| キー | 保存する値 |
| --- | --- |
| `Output` | 出力色の `GamutId`、`TransferId`、任意の `Parameters`。 |
| `Timeline` | 出力に追従する場合は `Mode: "FollowOutput"`。色を指定した場合は `Mode: "Explicit"` と `Color`（`Output` と同じ形式）を保存。 |
| `Background` | タイムラインに追従する場合は `Mode: "FollowTimeline"`。色を指定した場合は `Mode: "Explicit"` と `Color` を保存。 |
| `SdrPlacementWhiteNits` | SDR 基準白（nit）。 |
| `HdrTargetPeakNits` | HDR 目標ピーク輝度（nit）。 |

## 旧形式・不正な設定を開いたときの動作

- 開発版の `SchemaVersion: 2` や `DefaultScene` を欠く旧形式では、色設定の初期値でプレビューします。
- 未対応版や不正なデータの理由は、設定ツール画面とログに表示します。
- 有効な設定を［適用］で確定するまで、通常保存では読み取れなかった原文データをそのまま保持します。

## 関連ドキュメント・ソース

- **ユーザーガイド**: [プロジェクトのカラースペース設定](../../user-guide/project-color-settings.md)
- **関連ソース**:
  - [ProjectColorSettings.cs](../../../src/YMM4ColorManagementPlugin/ColorPipeline/Projects/ProjectColorSettings.cs)（色設定モデル）
  - [ProjectColorSettingsJson.cs](../../../src/YMM4ColorManagementPlugin/ColorPipeline/Projects/Serialization/ProjectColorSettingsJson.cs)（JSON シリアライザー）
  - [ProjectToolStateCodec.cs](../../../src/YMM4ColorManagementPlugin/Integration/Projects/ProjectToolStateCodec.cs)（YMM4 の保存と復元）

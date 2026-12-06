# CST 設定の保存例

［入力を継承］と［タイムラインに合わせる］を選んだ CST の保存データから、モードと色指定を抜き出した例です（実際のデータには白輝度・ガンマ・各マッピング方式のパラメーターなども含まれます）。入力を手動指定するときに使う色域と伝達関数も保持され、この例ではトーンマッピングと色域マッピングが無効です。

```json
{
	"Settings": {
		"Version": 1,
		"Input": { "Mode": "Automatic", "GamutId": "bt709-d65", "TransferId": "srgb" },
		"Output": { "Target": "TimelineColorSpace", "GamutId": "bt709-d65", "TransferId": "srgb" },
		"ToneMapping": { "MethodId": "None" },
		"GamutMapping": { "MethodId": "None" }
	}
}
```

## YMM4 互換トーンマッピングの保存値

- ［トーンマッピング］で［YMM4互換（HLG）］または［YMM4互換（PQ）］を選ぶと、`ToneMapping.MethodId` にそれぞれ `Ymm4Hlg` または `Ymm4Pq` が保存されます。
- 入力カラースペースは CST の入力設定で指定し、ピーク白は HLG で 1,000 nit、PQ で 10,000 nit に固定されます。カラーマネジメント接続時は配置先シーンの SDR 基準白へ、CST 単体時は 100 nit へマッピングされます。
- 色域マッピングと出力カラースペースは個別に設定できます。

## 未対応形式・未解決 ID を開いたときの動作

- **未対応の保存形式**: 該当エフェクトを無効化してプロジェクトを開き、エフェクト一覧に理由を表示します。保存時は元の設定データを保持します（設定し直す場合は新しい CST を追加してください）。
- **未解決の `MethodId`**: エフェクト名に方式 ID を表示し、その方式の設定を保持したまま保存できます（実行するには利用可能な方式を選び直します）。

## 再読込み後の色の解釈

- **`Input.Mode` が `Automatic` の場合**: カラーマネジメント接続時はその更新で直前の段が渡した色を使い、単体動作では sRGB を基準にします。保存されている `GamutId` と `TransferId` は手動指定へ切り替えたときに使う値です。
- **`Output.Target` が `TimelineColorSpace` の場合**: カラーマネジメント接続時の目標は、プロジェクトで現在有効なタイムラインカラースペースになります。
- **RGB ICC を継承する場合**: ［色域］と［伝達関数］には今回のフレームから取得したプロファイル名を表示します（プロジェクトにはモードと手動設定を保存し、再読込み後の表示は届いたフレームから求めます）。

## 関連ドキュメント・ソース

- **関連ドキュメント**:
  - [カラースペース変換エフェクト（CST）](../components/color-space-transform.md)
  - [プロジェクト色設定の保存形式](project-color-settings.md)
- **関連ソース**:
  - [CstSettingsSerialization.cs](../../../src/YMM4ColorManagementPlugin/VideoEffect/ColorSpaceTransform/Settings/Serialization/CstSettingsSerialization.cs)（CST 設定のシリアライザー）

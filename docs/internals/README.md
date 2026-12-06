# プラグインの設計と実装

YMM4ColorManagementPlugin の内部構成、各コンポーネントの責務、データ保存形式、ビルド・配布手順をまとめた開発者向けドキュメントです。

最初に全体像を把握したい場合は、次の 2 ページから読むのがおすすめです。

- [全体構成と設計方針](architecture/overview.md): YMM4 と各プロジェクトの責務・設計方針
- [1 フレームの処理の流れ](architecture/processing-flow.md): PQ 動画と透過 PNG ロゴを合成し、表示・書き出しへ渡すまでの具体例

## アーキテクチャ

| 知りたいこと | ページ |
| --- | --- |
| YMM4 が選んだソース・プロセッサへいつ接続するか | [YMM4 との接続](architecture/ymm4-integration.md) |
| シーンの設定を誰が保持し、いつ値が確定するか | [プロジェクトとシーンの設定](architecture/project-color-state.md) |
| エフェクト列・親子シーン・場面切り替えでどの色が届くか | [タイムライン合成](architecture/timeline-composition.md) |
| 色定義がどのように数値計画と画素変換につながるか | [カラースペース処理](architecture/color-processing.md) |
| 発行した画像を誰が保持し、いつ再利用できるか | [フレームと GPU 資源の寿命](architecture/frame-lifetime.md) |

## 同梱コンポーネント

各ページに処理条件・ソースの入口・動作詳細をまとめています。

- [WIC 静止画入力](components/wic-image-input.md)
- [FFmpeg 動画入力](components/ffmpeg-video-input.md)
- [カラースペース変換エフェクト（CST）](components/color-space-transform.md)
- [プレビュー](components/preview.md)
- [FFmpeg 出力](components/ffmpeg-writer.md)

## 保存形式・開発手順

- **保存形式**
  - [プロジェクト設定の保存形式](formats/project-color-settings.md)
  - [CST 設定の保存形式](formats/cst-settings.md)
- **開発・配布**
  - [Windows でのビルドと試験](development/build-and-tests.md)
  - [配布物の作成と再検査](development/packaging-and-deployment.md)

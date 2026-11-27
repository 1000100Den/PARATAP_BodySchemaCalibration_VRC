# 検証B 初版（v0.1.0）の確認手順と確認ポイント

対象環境：Shinano_DollBody のテスト用アバター（Shinano_DollBody_CalibrationTest）、Unity 2022.3.22f1、SDK 3.10.6、NDMF／MA 導入済みプロジェクト。

## 手順0：コンパイル確認

1. `BodySchemaCalibration/` フォルダをプロジェクトの `Assets/` 直下にコピーする
2. Unity の Console でコンパイルエラーが無いことを確認する
3. エラーが出た場合は、エラー全文（Console のスクリーンショットではなくテキスト）を共有してください。特に初版では次の API 名が実物と合っているかが最初の切り分け対象です
   - `VRCScaleConstraint` の `ScaleAtRest`／`ScaleOffset`／`AddSource`／`ApplyConfigurationChanges`／`ActivateConstraint`
   - `ModularAvatarMergeAnimator` の `animator`／`layerType`／`pathMode`／`matchAvatarWriteDefaults`
   - `ModularAvatarParameters` の `ParameterConfig` 各フィールド（`nameOrPrefix`／`syncType`／`defaultValue`／`hasExplicitDefaultValue` 等）
   - `ModularAvatarMenuItem` の `Control`／`MenuSource`（列挙型は `SubmenuSource`。初版の `menuSource`／`MenuSource` は綴り違いで、2026-11-28 に公式ドキュメントで正しい名前を確認して修正済み）
   - NDMF の `InPhase(BuildPhase.Generating).BeforePlugin("nadena.dev.modular-avatar")` の順序指定

## 手順1：生成値の全量対比（診断ログ）

1. テスト用アバターにコンポーネントを付け、全部位有効＋補償有効でアップロード（または Gesture Manager 実行）する
2. Console の `[BodySchemaCalibration]` ログを確認し、期待値と対比する

期待値（Shinano_DollBody_CalibrationTest の場合）：

| 部位 | Scale At Rest | Scale Offset | 根拠 |
|---|---|---|---|
| 前腕（左右とも想定） | (1,1,1) | 1.245312 | 検証A-2 の手動構成の実測（右）。左は未実測のため初回は実測として記録する |
| 下腿（左右とも想定） | (1,1,1) | 1.344 | 検証B-0 の手動構成の実測（右）。左は同上 |

3. 補償側のログ（「補償:」行）の期待値：初回実測では ActivateConstraint() が既定値 (1,1,1) を保持してしまい不一致となった（2026-11-28）。修正版では本体と同じ明示設定方式に変更し、期待値は手（Hand.R／L）が Scale Offset 1.245312、足（Foot.R／L）が 1.344、Scale At Rest はいずれも (1,1,1)

## 手順2：Gesture Manager での観察

部位ごとに Radial を 0／約0.43／1 に動かし、対象ボーンの Scale（Inspector）と見た目を確認する。

| Radial | 期待されるボーン Scale |
|---|---|
| 0 | 0.7 |
| 約0.43（3/7） | 1.0 |
| 1 | 1.4 |

## 手順3：補償の確認（Gesture Manager）

補償有効の状態で前腕の Radial を 1（1.4倍）まで動かし、手の大きさが変わらないかを確認する。
- 期待値：手の見た目の大きさは等倍のまま、前腕だけが伸びる
- 補償を無効にして再ビルドすると、手も一緒に大きくなる（検証A実機で観察された副作用）こととの対比も確認する

## 手順4：実機確認

検証A／A-3／B-0 と同じ観点で確認する：手・足の位置のずれ、伸縮の見え方、破綻の有無、Radial を戻したときの復帰。あわせて補償オン／オフでの到達感覚の違い（検証A実機で「手が大きくなった感覚」が報告された点）も観察する。

## 報告形式

不一致があった場合は、これまでの合意通り「期待値と実測値の対比」でお願いします。コンパイルエラーは Console のテキスト、実行時エラーは Editor.log の該当部分を共有してください。

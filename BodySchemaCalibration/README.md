# PARATAP Body Schema Calibration（検証B・初版 v0.1.0）

身体図式キャリブレーションを VRChat アバター上で行うための、非破壊（NDMF／Modular Avatar 前提）のアバター側コンポーネントです。方式は検証A系で確定した VRC Scale Constraint 方式です。

## 初版の範囲

- 対象部位：前腕 左右＋下腿 左右（部位ごとに有効／無効を切り替え可能）
- 操作：Expressions メニューの Radial Puppet で部位ごとに伸縮（0→0.7倍、3/7→1.0倍、1→1.4倍の線形マッピング）
- 末端の大きさ補償：手・足の大きさが親の伸縮で変わらないようにする補償を、Inspector のトグルで有効／無効にできる
- 診断ログ：ビルド時に生成内容（対象ボーン、Scale At Rest、Scale Offset、祖先チェーンの内訳）を Unity Console へ出力する
- ワールド駆動モード（Contact）は初版には含みません。Receiver のフィールド名とワールド由来 Sender への Allow Self／Others の作用が未確認のため、テストワールドでの確認後に次版で追加します

## 前提

- Unity 2022.3.22f1、VRC SDK（Base／Avatars）3.10.6
- NDMF と Modular Avatar が導入済みのプロジェクト
- Humanoid アバター

## 導入と使い方

1. このフォルダ（`BodySchemaCalibration/`）を Unity プロジェクトの `Assets/` 直下にコピーする（asmdef は同梱しない。Assembly-CSharp／Assembly-CSharp-Editor としてコンパイルされる）
2. 対象アバターのルート（または任意の子）にコンポーネント `PARATAP/Body Schema Calibration` を付ける
3. Inspector で対象部位と補償の有無を設定する
4. 通常通りアップロードする。ビルド時にクローン側へ実体が生成され、元のアバターは変更されない
5. 生成された Animator Controller は `Assets/BodySchemaCalibration_Generated/` に保存される（ビルドのたびに再生成される）

## 既知の注意点

- アップロード画面（ビルド前）では「The following component types are found on the Avatar and will be removed by the client: BodySchemaCalibration」という警告が出ます。これは SDK がビルド前のシーン上のアバターを走査した表示で、ビルド時にはプラグインがコンポーネントを除去するため、アップロードされるアバターには残りません。除去の実行は Console の診断ログ（「設定コンポーネントをクローンから除去しました」）で確認できます

- 補償側の制約は `ActivateConstraint()` で現在の関係をキャプチャする方式で、期待通りに末端のワールドスケールが保たれるかは実機確認が前提です（`docs/verification-b-checklist.md` 参照）
- 収縮側は、対象の関節を伸ばし切った姿勢では手・足の位置が物理的に届かなくなる／浮くことがあります（検証A-3／B-0 で確認済みの制約）。タスク設計側で届く範囲に目標を置いてください

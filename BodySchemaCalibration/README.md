# PARATAP Body Schema Calibration（v0.2.0：検証C-0 対応）

身体図式キャリブレーションを VRChat アバター上で行うための、非破壊（NDMF／Modular Avatar 前提）のアバター側コンポーネントです。方式は検証A系で確定した VRC Scale Constraint 方式です。

## 範囲

- 対象部位：前腕 左右＋下腿 左右（部位ごとに有効／無効を切り替え可能）
- 操作：Expressions メニューの Radial Puppet で部位ごとに伸縮（0→0.7倍、3/7→1.0倍、1→1.4倍の線形マッピング）
- 末端の大きさ補償：手・足の大きさが親の伸縮で変わらないようにする補償を、Inspector のトグルで有効／無効にできる
- 診断ログ：ビルド時に生成内容（対象ボーン、Scale At Rest、Scale Offset、祖先チェーンの内訳）を Unity Console へ出力する
- ワールド駆動モード（検証C-0、v0.2 で追加）：Inspector の「ワールド駆動モード」を有効にすると、右前腕のみを対象に以下を生成する
  - Contact Receiver（Proximity）2系統：伸長用（タグ `BodyCalibExt`、パラメータ `BodyCalib/WdExt_ForearmR`）／収縮用（タグ `BodyCalibShr`、パラメータ `BodyCalib/WdShr_ForearmR`）。配置はアバタールート直下の胸の高さ、半径 1.0m、Local Only、Advanced Parameters の SenderType 有効
  - ワールド駆動ステートマシン：メニューの「World Drive」トグルで手動（Radial）と切り替え。近接度が 0.01 を超え、かつ送信元がワールド（`_SenderType == 3`）のときだけ伸長／収縮へ遷移し、両パラメータが 0 に戻れば中立（1.0倍）へ復帰する
  - 確認用インジケーター：胸元の小球3つ（Ext／Shr は近接度で拡大、World は SenderType==3 の間だけ表示）。C-0 の確認専用で、不要になれば生成を外す予定
  - 確認手順は `docs/verification-c0-checklist.md` を参照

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

- 補償側の制約も本体と同じ明示設定方式です（`ActivateConstraint()` は NDMF ビルド内では再計算しなかったため不採用。経緯は `docs/verification-b-checklist.md` と設計書を参照）。生成値の全量対比と実機動作は確認済みです
- 収縮側は、対象の関節を伸ばし切った姿勢では手・足の位置が物理的に届かなくなる／浮くことがあります（検証A-3／B-0 で確認済みの制約）。タスク設計側で届く範囲に目標を置いてください

# API調査（検証B実装・初段）：Scale Constraint 生成と NDMF／MA 生成方法

- 調査日：2026-11-27
- 一次情報：VRChat公式 Creator Docs「Constraints API」「Scale Constraint」、Modular Avatar 公式ドキュメント「Merge Animator」
- 前提環境：Unity 2022.3.22f1、VRC SDK 3.10.6

## 1. VRC Scale Constraint のコード生成（公式APIで確認済み）

- 型：`VRC.SDK3.Dynamics.Constraint.Components.VRCScaleConstraint`（基底は VRCConstraintBase）。
- 共通プロパティ（全 VRC Constraint 共通）：`IsActive`、`GlobalWeight`、`Locked`、`TargetTransform`（null の場合は付けた Transform 自身が対象）、`SmoothingFactor`、`SolveInLocalSpace`、`FreezeToWorld`、`RebakeOffsetsWhenUnfrozen`。
- スケール固有：`ScaleAtRest`（全体 Weight が 0 のときの対象のスケール）、`ScaleOffset`（結果に適用されるオフセット）。命名規則は公式APIページの「At-Rest and Offset Values」の通り（Position 版が PositionAtRest／PositionOffset であることからも Scale 版の名前が確定する）。
- Sources の操作：`AddSource(VRCConstraintSource)`／`SetSource`／`SetSources`／`ClearSources` 等のヘルパーが公式に用意されている。`VRCConstraintSource` は `new VRCConstraintSource(transform, weight)` で生成する。公式ページは Udon 向けに「生の Sources リスト直接操作は非推奨」とするが、**「The Sources list is safe to use in … SDK tooling written in C#」と明記**されており、NDMF プラグイン（エディタ用 C#）ではヘルパー・リストのどちらも使用可。本プロジェクトでは KemoLeg での合意と同様にヘルパー優先とする。
- 変更後は `ApplyConfigurationChanges()` を必ず呼ぶ（複数プロパティを変更する場合は全変更の後に1回）。
- `ActivateConstraint()` は「現在のオフセットを保持したまま有効化＋ロックする」メソッドで、エディタの Activate ボタンと等価。手動検証（検証A-2／B-0）で得た Scale Offset はこの Activate 相当のキャプチャで得られた値である。

### 生成手順の設計判断

- プラグインでは、プロパティを明示設定する方式を主とする：`ScaleAtRest` ＝対象ボーンのビルド時点の localScale、`ScaleOffset` ＝祖先チェーン（対象ボーンを除く）の localScale 積、`GlobalWeight` ＝1、`IsActive` ＝true、最後に `ApplyConfigurationChanges()`。
- 根拠：計算式は検証A-2（前腕 1.245312）と検証B-0（下腿 1.344）の2実測で裏付け済み。明示設定は決定的で、診断ログで期待値と生成値を全量対比できる。
- フォールバック：初版の実機照合で生成値が手動構成と一致しない場合は、`ActivateConstraint()` 方式（コンポーネント追加→ソース追加→対象ボーンが静止姿勢のうちに Activate でキャプチャ）へ切り替える。
- Freeze Scale Axes は新規追加時のデフォルトのまま触らない（手動検証はデフォルト状態で成立したため）。プロパティ名と意味付けは初版ビルドの診断対象に含め、想定と違えば切り分ける。

## 2. NDMF／Modular Avatar のプログラム生成（公式ドキュメントで確認済み）

- `ModularAvatarMergeAnimator`：フィールドはマージする Animator（`animator`）、`layerType`（FX 等）、`pathMode`、`layerPriority`、`matchAvatarWriteDefaults` 等。パスの解釈はデフォルトでコンポーネント相対。**本プロジェクトの構成**：アバタールート直下にホルダーオブジェクトを置き、ダミー類と Merge Animator をその配下にまとめることで、クリップのパスをホルダー相対の単純なもの（ダミー名のみ）にできる。
- パラメータとメニューは `ModularAvatarParameters`／`ModularAvatarMenuItem`／`ModularAvatarMenuInstaller` を同様にコードから生成する（NDMF プラグインから MA コンポーネントを生成する構成は、Animator As Code／Modular Avatar As Code 等の先行ライブラリでも採られている確立したパターン）。
- 依存ライブラリの判断：AnimatorController の構築は UnityEditor.Animations の標準 API で手書きし、MA コンポーネントも AddComponent とフィールド設定で直接生成する。外部ライブラリ（AnimatorAsCode 等）への依存は追加しない。
- プラグインの実行フェーズと MA との順序（MA のマージ処理より前に当プラグインの生成が終わること）は、使用する NDMF／MA のバージョンに合わせて実装開始時に確認する。

## 3. Contact Receiver の生成（ワールド駆動モード用）→ フィールド名を確認済み（2026-11-28）

- 型：`VRC.SDK3.Dynamics.Contact.Components.VRCContactReceiver`。基底型 `ContactReceiver` と `ContactBase` は `VRC.Dynamics` 名前空間（VRC.Dynamics.dll）。
- フィールド名は、現行 SDK で動作している公開実装（VRCFury の HapticContactsService、Modular Avatar／Avatar Optimizer のテストコード）で照合した：
  - `parameter`（string）、`receiverType`（`ContactReceiver.ReceiverType`：Constant／OnEnter／Proximity）、`collisionTags`（`List<string>`、代入・Add とも可）
  - `shapeType`（`ContactBase.ShapeType`：Sphere／Capsule／Box）、`radius`／`height`／`size`、`position`（形状オフセット）、`rotation`
  - `allowSelf`／`allowOthers`／`localOnly`（いずれも bool）
  - `advancedParameters`（`ContactReceiver.AdvancedParameter` フラグ列挙。`SenderType`＝1、`SenderLocalPosition`、`SenderLossyScale`、`SenderVelocity` 等）。`{parameter}_SenderType` のサフィックスは定数 `ContactReceiver.PARAM_SENDER_TYPE`＝`"_SenderType"`。
- 注意：Avatar Optimizer は `advancedParameters` の利用を SDK バージョン条件（#if）で囲っているため、SDK 3.10.6 で当該フィールドが使えるかはコンパイルで最終確認する。エラーが出た場合は SerializedObject 経由等の代替に切り替える。
- ワールド側 Sender はコード生成せず、シーン上で手動設定する（手順書で指定）。

## 4. 実装開始時に実物で確認する事項（残り）

1. VRCScaleConstraint の Freeze Scale Axes のプロパティ名とデフォルト値（初版では触らない方針で確定し、実測でも問題なし）。
2. ~~VRCContactReceiver／VRCContactSender のフィールド名~~ → 第3節で確認済み（2026-11-28）。`advancedParameters` も SDK 3.10.6 でコンパイルでき、Receiver の生成ログが期待値通り出ることを本人の Gesture Manager ビルドで確認済み（2026-11-28）。
3. NDMF プラグインの登録方法と MA に対する実行順序（検証B初版で確認済み：`InPhase(BuildPhase.Generating).BeforePlugin("nadena.dev.modular-avatar")`）。
4. MA コンポーネント各フィールドの正確な名前（検証B初版のイテレーションで確認済み：`MenuSource`／`SubmenuSource`、Radial は Rotation のみにパラメータ指定、等）。

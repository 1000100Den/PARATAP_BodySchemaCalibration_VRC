using System;
using System.Collections.Generic;
using System.IO;
using nadena.dev.modular_avatar.core;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.Contact.Components;

namespace PARATAP.BodySchemaCalibration.Editor
{
    /// <summary>
    /// ビルド時の生成処理本体。
    /// 方式は検証A系で確定した VRC Scale Constraint 方式：
    /// 非 Humanoid ダミーのスケールを FX レイヤーで駆動し、制約で Humanoid ボーンへ伝える。
    /// Scale Offset は「対象ボーンを除く祖先チェーンの localScale 積」で計算する
    /// （検証A-2：前腕 1.245312、検証B-0：下腿 1.344 の2実測で裏付け済み）。
    ///
    /// v0.2（検証C-0）：ワールド駆動モードを追加。右前腕のみを対象に、
    /// Contact Receiver（Proximity）2系統とワールド駆動ステートマシン、
    /// 確認用インジケーターを生成する。設計は docs/design-verification-c.md。
    /// </summary>
    public static class BodySchemaCalibrationGenerator
    {
        private const string LogPrefix = "[BodySchemaCalibration]";
        private const string HolderName = "BodySchemaCalibration";
        private const string GeneratedFolder = "Assets/BodySchemaCalibration_Generated";
        private const float RatioMin = 0.7f;   // 収縮端（2026-11-27 決定：文献の 0.6 ではなく実機確認済みの 0.7）
        private const float RatioMax = 1.4f;   // 伸長端
        private const float NeutralParam = 3f / 7f; // パラメータ値で 1.0 倍になる位置（0.7→1.4 の線形補間）

        // ワールド駆動（検証C-0、右前腕のみ）
        private const string WdModeParam = "BodyCalib/WorldDrive";
        private const string WdExtParam = "BodyCalib/WdExt_ForearmR";
        private const string WdShrParam = "BodyCalib/WdShr_ForearmR";
        private const string WdExtSenderTypeParam = WdExtParam + "_SenderType"; // ContactReceiver.PARAM_SENDER_TYPE
        private const string WdShrSenderTypeParam = WdShrParam + "_SenderType";
        private const string WdExtTag = "BodyCalibExt";
        private const string WdShrTag = "BodyCalibShr";
        private const float WdReceiverRadius = 1.0f; // C-0 の実測用ベースライン
        private const float WdThreshold = 0.01f;     // ワールド駆動ステートの遷移しきい値

        private sealed class PartDef
        {
            public string Key;            // 例: ForearmR
            public string DisplayName;    // メニュー表示名
            public HumanBodyBones Bone;   // 対象ボーン
            public HumanBodyBones EndBone; // 大きさ補償の対象（手・足）
            public Func<BodySchemaCalibration, bool> Enabled;
            public string ParamName => "BodyCalib/" + Key;
            public string DummyName => "ScaleSource_" + Key;
        }

        private static readonly PartDef[] Parts =
        {
            new PartDef { Key = "ForearmR",  DisplayName = "Forearm R",  Bone = HumanBodyBones.RightLowerArm, EndBone = HumanBodyBones.RightHand, Enabled = c => c.enableForearmR },
            new PartDef { Key = "ForearmL",  DisplayName = "Forearm L",  Bone = HumanBodyBones.LeftLowerArm,  EndBone = HumanBodyBones.LeftHand,  Enabled = c => c.enableForearmL },
            new PartDef { Key = "LowerLegR", DisplayName = "Lower Leg R", Bone = HumanBodyBones.RightLowerLeg, EndBone = HumanBodyBones.RightFoot, Enabled = c => c.enableLowerLegR },
            new PartDef { Key = "LowerLegL", DisplayName = "Lower Leg L", Bone = HumanBodyBones.LeftLowerLeg,  EndBone = HumanBodyBones.LeftFoot,  Enabled = c => c.enableLowerLegL },
        };

        public static void Run(BuildContext ctx)
        {
            var avatarRoot = ctx.AvatarRootObject;
            if (avatarRoot == null) return;

            var settings = avatarRoot.GetComponentsInChildren<BodySchemaCalibration>(true);
            if (settings.Length == 0) return;

            foreach (var setting in settings)
            {
                try
                {
                    Generate(avatarRoot, setting);
                }
                catch (Exception e)
                {
                    Debug.LogError($"{LogPrefix} 生成に失敗しました: {e}");
                }
                finally
                {
                    // 非破壊：クローン側の設定コンポーネントは役目を終えたので除去する（元アバターには影響しない）
                    UnityEngine.Object.DestroyImmediate(setting);
                    Debug.Log($"{LogPrefix} 設定コンポーネントをクローンから除去しました");
                }
            }
        }

        private static void Generate(GameObject avatarRoot, BodySchemaCalibration setting)
        {
            var animator = avatarRoot.GetComponent<Animator>();
            if (animator == null || animator.avatar == null || !animator.avatar.isHuman)
            {
                Debug.LogError($"{LogPrefix} Humanoid の Animator が見つからないため生成を中止します");
                return;
            }

            // ホルダー（ダミーと MA コンポーネントの置き場）。アバタールート直下に置く
            var holder = new GameObject(HolderName);
            holder.transform.SetParent(avatarRoot.transform, false);

            var activeParts = new List<PartDef>();
            GameObject fixedSource = null; // 末端補償用の固定ソース（スケール常時 1）

            foreach (var part in Parts)
            {
                if (!part.Enabled(setting)) continue;

                var bone = animator.GetBoneTransform(part.Bone);
                if (bone == null)
                {
                    Debug.LogWarning($"{LogPrefix} {part.Key}: 対象ボーン {part.Bone} が見つからないためスキップします");
                    continue;
                }

                // スケールソース用ダミー
                var dummy = new GameObject(part.DummyName);
                dummy.transform.SetParent(holder.transform, false);

                // Scale Constraint（明示設定方式）
                // Offset は「祖先チェーンの積 × 対象ボーン自身の静止時 localScale」。
                // 本プロジェクトのテストアバターではボーン自身の localScale が (1,1,1) のため
                // 祖先チェーンの積と一致する（手動実測 1.245312／1.344 と一致することを確認済み）。
                var constraint = bone.gameObject.AddComponent<VRCScaleConstraint>();
                constraint.GlobalWeight = 1f;
                constraint.ScaleAtRest = bone.localScale;
                var offset = Vector3.Scale(
                    AncestorScaleProduct(bone, avatarRoot.transform, out var chain),
                    bone.localScale);
                constraint.ScaleOffset = offset;
                constraint.AddSource(new VRCConstraintSource(dummy.transform, 1f));
                constraint.IsActive = true;
                constraint.ApplyConfigurationChanges();

                Debug.Log($"{LogPrefix} {part.Key}: bone={GetPath(bone, avatarRoot.transform)} " +
                          $"ScaleAtRest={Fmt(constraint.ScaleAtRest)} ScaleOffset={Fmt(constraint.ScaleOffset)} " +
                          $"ancestors={chain}");

                // 末端（手・足）の大きさ補償
                if (setting.compensateEndSize)
                {
                    var endBone = animator.GetBoneTransform(part.EndBone);
                    if (endBone == null)
                    {
                        Debug.LogWarning($"{LogPrefix} {part.Key}: 末端ボーン {part.EndBone} が見つからないため補償をスキップします");
                    }
                    else
                    {
                        if (fixedSource == null)
                        {
                            fixedSource = new GameObject("FixedSource_EndSize");
                            fixedSource.transform.SetParent(holder.transform, false);
                        }

                        // 補償側も明示設定方式とする。ソースが固定（スケール 1）のため、
                        // Offset を「末端ボーンの祖先チェーンの積 × 末端ボーン自身の静止時 localScale」
                        // （＝静止時のワールドスケール相当）に設定すると、親が伸縮しても
                        // 末端のワールドスケールが静止時の値に保たれることが期待値。
                        // 当初採用した ActivateConstraint() は、NDMF ビルド内では既定値 (1,1,1) を
                        // 保持するだけでエディタの Activate ボタンのような再計算をしなかった
                        // （2026-11-28 の診断ログで確認）ため使わない。
                        var endConstraint = endBone.gameObject.AddComponent<VRCScaleConstraint>();
                        endConstraint.GlobalWeight = 1f;
                        endConstraint.ScaleAtRest = endBone.localScale;
                        var endOffset = Vector3.Scale(
                            AncestorScaleProduct(endBone, avatarRoot.transform, out var endChain),
                            endBone.localScale);
                        endConstraint.ScaleOffset = endOffset;
                        endConstraint.AddSource(new VRCConstraintSource(fixedSource.transform, 1f));
                        endConstraint.IsActive = true;
                        endConstraint.ApplyConfigurationChanges();

                        Debug.Log($"{LogPrefix} {part.Key} 補償: endBone={GetPath(endBone, avatarRoot.transform)} " +
                                  $"ScaleAtRest={Fmt(endConstraint.ScaleAtRest)} ScaleOffset={Fmt(endConstraint.ScaleOffset)} " +
                                  $"ancestors={endChain}");
                    }
                }

                activeParts.Add(part);
            }

            if (activeParts.Count == 0)
            {
                Debug.LogWarning($"{LogPrefix} 有効な部位が無いため FX／メニューは生成しません");
                return;
            }

            // ワールド駆動（検証C-0）：右前腕が有効な場合のみ
            bool worldDrive = false;
            Vector3 chestLocal = Vector3.zero;
            if (setting.enableWorldDrive)
            {
                if (activeParts.Exists(p => p.Key == "ForearmR"))
                {
                    worldDrive = true;
                    chestLocal = GetChestLocalPosition(avatarRoot, animator);
                    GenerateWorldDriveReceivers(avatarRoot, chestLocal);
                    GenerateIndicators(holder, chestLocal);
                }
                else
                {
                    Debug.LogWarning($"{LogPrefix} ワールド駆動が有効ですが右前腕が無効なため、Receiver は生成しません");
                }
            }

            var controller = BuildController(activeParts, worldDrive);
            AttachModularAvatar(holder, controller, activeParts, worldDrive);

            Debug.Log($"{LogPrefix} 生成完了: 部位 {activeParts.Count} 件、補償 {(setting.compensateEndSize ? "あり" : "なし")}、ワールド駆動 {(worldDrive ? "あり（右前腕）" : "なし")}");
        }

        /// <summary>
        /// 対象ボーンを除く祖先チェーン（アバタールートの子〜親ボーン）の localScale 積。
        /// </summary>
        private static Vector3 AncestorScaleProduct(Transform bone, Transform avatarRoot, out string chain)
        {
            var product = Vector3.one;
            var names = new List<string>();
            var t = bone.parent;
            while (t != null && t != avatarRoot)
            {
                product = Vector3.Scale(product, t.localScale);
                names.Add($"{t.name}={Fmt(t.localScale)}");
                t = t.parent;
            }
            names.Reverse();
            chain = string.Join(" * ", names);
            return product;
        }

        // ------------------------------------------------------------------
        // ワールド駆動（検証C-0）
        // ------------------------------------------------------------------

        /// <summary>
        /// Receiver の配置基準点（胸の高さ）をアバタールートのローカル座標で返す。
        /// Chest ボーンが無ければ Spine、それも無ければ (0, 1.2, 0) を使う。
        /// </summary>
        private static Vector3 GetChestLocalPosition(GameObject avatarRoot, Animator animator)
        {
            var chest = animator.GetBoneTransform(HumanBodyBones.Chest)
                        ?? animator.GetBoneTransform(HumanBodyBones.Spine);
            if (chest == null) return new Vector3(0f, 1.2f, 0f);
            return avatarRoot.transform.InverseTransformPoint(chest.position);
        }

        private static void GenerateWorldDriveReceivers(GameObject avatarRoot, Vector3 chestLocal)
        {
            CreateReceiver(avatarRoot, "WdReceiverExt_ForearmR", chestLocal, WdExtParam, WdExtTag);
            CreateReceiver(avatarRoot, "WdReceiverShr_ForearmR", chestLocal, WdShrParam, WdShrTag);
        }

        private static void CreateReceiver(GameObject avatarRoot, string objName, Vector3 localPos, string paramName, string tag)
        {
            var obj = new GameObject(objName);
            obj.transform.SetParent(avatarRoot.transform, false);
            obj.transform.localPosition = localPos;

            // フィールド名は VRCFury 等の現行実装で照合済み（docs/api-research.md 第3節）
            var recv = obj.AddComponent<VRCContactReceiver>();
            recv.shapeType = ContactBase.ShapeType.Sphere;
            recv.radius = WdReceiverRadius;
            recv.position = Vector3.zero;
            recv.parameter = paramName;
            recv.receiverType = ContactReceiver.ReceiverType.Proximity;
            recv.collisionTags = new List<string> { tag };
            recv.allowSelf = true;
            recv.allowOthers = true;
            recv.localOnly = true;
            recv.advancedParameters = ContactReceiver.AdvancedParameter.SenderType;

            Debug.Log($"{LogPrefix} ワールド駆動 Receiver: {objName} param={paramName} tag={tag} " +
                      $"radius={WdReceiverRadius} pos={Fmt(localPos)} allowSelf=True allowOthers=True localOnly=True advanced=SenderType");
        }

        /// <summary>
        /// C-0 確認用インジケーター（胸元に置く小球3つ）。
        /// Ext／Shr は近接度で大きさが変わり、World は SenderType==3 の間だけ表示される。
        /// スケールは FX レイヤー（BuildController 内）で駆動する。
        /// </summary>
        private static void GenerateIndicators(GameObject holder, Vector3 chestLocal)
        {
            CreateIndicator(holder, "WdIndicatorExt", chestLocal + new Vector3(-0.13f, -0.05f, 0.16f));
            CreateIndicator(holder, "WdIndicatorShr", chestLocal + new Vector3(0.13f, -0.05f, 0.16f));
            CreateIndicator(holder, "WdIndicatorWorld", chestLocal + new Vector3(0f, 0.08f, 0.16f));
        }

        private static void CreateIndicator(GameObject holder, string objName, Vector3 localPos)
        {
            var obj = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            obj.name = objName;
            var collider = obj.GetComponent<Collider>();
            if (collider != null) UnityEngine.Object.DestroyImmediate(collider);
            obj.transform.SetParent(holder.transform, false);
            obj.transform.localPosition = localPos;
            obj.transform.localScale = Vector3.zero;
        }

        // ------------------------------------------------------------------
        // Animator Controller の生成
        // 部位ごとに 1 レイヤー、1D Blend Tree（0→0.7倍 / 3/7→1.0倍 / 1→1.4倍）。
        // クリップは検証Aの教訓に従い、t=0 と t=1 の両方にキーが入り長さ 1 秒になる形で作る
        // （AnimationCurve.Constant(0, 1, v) がこれを満たす）。
        // ワールド駆動が有効な場合、右前腕レイヤーはステートマシン構成になる
        // （手動／中立／伸長／収縮。遷移条件に _SenderType==3 を含める）。
        // ------------------------------------------------------------------
        private static AnimatorController BuildController(List<PartDef> activeParts, bool worldDrive)
        {
            if (!AssetDatabase.IsValidFolder(GeneratedFolder))
            {
                AssetDatabase.CreateFolder("Assets", "BodySchemaCalibration_Generated");
            }

            var controllerPath = GeneratedFolder + "/BodySchemaCalibration_FX.controller";
            if (AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath) != null)
            {
                AssetDatabase.DeleteAsset(controllerPath);
            }

            var controller = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);

            if (worldDrive)
            {
                controller.AddParameter(WdModeParam, AnimatorControllerParameterType.Bool);
                controller.AddParameter(WdExtParam, AnimatorControllerParameterType.Float);
                controller.AddParameter(WdShrParam, AnimatorControllerParameterType.Float);
                controller.AddParameter(WdExtSenderTypeParam, AnimatorControllerParameterType.Int);
                controller.AddParameter(WdShrSenderTypeParam, AnimatorControllerParameterType.Int);
            }

            bool firstLayer = true;
            foreach (var part in activeParts)
            {
                controller.AddParameter(part.ParamName, AnimatorControllerParameterType.Float);

                var clip070 = MakeScaleClip($"Scale_{part.Key}_070", part.DummyName, RatioMin);
                var clip100 = MakeScaleClip($"Scale_{part.Key}_100", part.DummyName, 1f);
                var clip140 = MakeScaleClip($"Scale_{part.Key}_140", part.DummyName, RatioMax);
                AssetDatabase.AddObjectToAsset(clip070, controller);
                AssetDatabase.AddObjectToAsset(clip100, controller);
                AssetDatabase.AddObjectToAsset(clip140, controller);

                var manualTree = new BlendTree
                {
                    name = $"Blend_{part.Key}",
                    blendType = BlendTreeType.Simple1D,
                    blendParameter = part.ParamName,
                    useAutomaticThresholds = false,
                    minThreshold = 0f,
                    maxThreshold = 1f,
                };
                manualTree.AddChild(clip070, 0f);
                manualTree.AddChild(clip100, NeutralParam);
                manualTree.AddChild(clip140, 1f);
                AssetDatabase.AddObjectToAsset(manualTree, controller);

                AnimatorStateMachine sm;
                if (worldDrive && part.Key == "ForearmR")
                {
                    sm = BuildWorldDriveStateMachine(part, manualTree, clip070, clip100, clip140, controller);
                }
                else
                {
                    sm = new AnimatorStateMachine
                    {
                        name = $"BodyCalib {part.Key}",
                        hideFlags = HideFlags.HideInHierarchy,
                    };
                    var state = sm.AddState("Scale");
                    state.motion = manualTree;
                    sm.defaultState = state;
                }
                AssetDatabase.AddObjectToAsset(sm, controller);

                var layer = new AnimatorControllerLayer
                {
                    name = $"BodyCalib {part.Key}",
                    defaultWeight = 1f,
                    stateMachine = sm,
                };

                // ベースレイヤー（index 0）は CreateAnimatorControllerAtPath が作るため、最初の部位で置き換える
                if (firstLayer)
                {
                    var layers = controller.layers;
                    layers[0] = layer;
                    controller.layers = layers;
                    firstLayer = false;
                }
                else
                {
                    controller.AddLayer(layer);
                }
            }

            if (worldDrive)
            {
                AddIndicatorLayers(controller);
            }

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
            return controller;
        }

        /// <summary>
        /// 右前腕のワールド駆動ステートマシン。
        /// Manual（Radial）⇔ WDNeutral（1.0固定）をモード Bool で切り替え、
        /// WDNeutral から近接度と SenderType（==3：ワールド由来）で伸長／収縮へ遷移する。
        /// 両パラメータが 0 に戻れば中立へ復帰する（ブース離脱時のフェイルセーフ）。
        /// </summary>
        private static AnimatorStateMachine BuildWorldDriveStateMachine(
            PartDef part, BlendTree manualTree,
            AnimationClip clip070, AnimationClip clip100, AnimationClip clip140,
            AnimatorController controller)
        {
            var sm = new AnimatorStateMachine
            {
                name = $"BodyCalib {part.Key}",
                hideFlags = HideFlags.HideInHierarchy,
            };

            var manual = sm.AddState("Manual");
            manual.motion = manualTree;

            var neutral = sm.AddState("WD Neutral");
            neutral.motion = clip100;

            var extTree = new BlendTree
            {
                name = "Blend_WdExt",
                blendType = BlendTreeType.Simple1D,
                blendParameter = WdExtParam,
                useAutomaticThresholds = false,
                minThreshold = 0f,
                maxThreshold = 1f,
            };
            extTree.AddChild(clip100, 0f);
            extTree.AddChild(clip140, 1f);
            AssetDatabase.AddObjectToAsset(extTree, controller);
            var ext = sm.AddState("WD Ext");
            ext.motion = extTree;

            var shrTree = new BlendTree
            {
                name = "Blend_WdShr",
                blendType = BlendTreeType.Simple1D,
                blendParameter = WdShrParam,
                useAutomaticThresholds = false,
                minThreshold = 0f,
                maxThreshold = 1f,
            };
            shrTree.AddChild(clip100, 0f);
            shrTree.AddChild(clip070, 1f);
            AssetDatabase.AddObjectToAsset(shrTree, controller);
            var shr = sm.AddState("WD Shr");
            shr.motion = shrTree;

            sm.defaultState = manual;

            // モード切替
            AddTransition(manual, neutral, (AnimatorConditionMode.If, 0f, WdModeParam));
            AddTransition(neutral, manual, (AnimatorConditionMode.IfNot, 0f, WdModeParam));
            AddTransition(ext, manual, (AnimatorConditionMode.IfNot, 0f, WdModeParam));
            AddTransition(shr, manual, (AnimatorConditionMode.IfNot, 0f, WdModeParam));

            // 中立 → 伸長／収縮（近接度 > しきい値 かつ ワールド由来）
            AddTransition(neutral, ext,
                (AnimatorConditionMode.Greater, WdThreshold, WdExtParam),
                (AnimatorConditionMode.Equals, 3f, WdExtSenderTypeParam));
            AddTransition(neutral, shr,
                (AnimatorConditionMode.Greater, WdThreshold, WdShrParam),
                (AnimatorConditionMode.Equals, 3f, WdShrSenderTypeParam));

            // 伸長／収縮 → 中立（近接度が戻る、またはワールド由来でなくなる）
            AddTransition(ext, neutral, (AnimatorConditionMode.Less, WdThreshold, WdExtParam));
            AddTransition(ext, neutral, (AnimatorConditionMode.NotEqual, 3f, WdExtSenderTypeParam));
            AddTransition(shr, neutral, (AnimatorConditionMode.Less, WdThreshold, WdShrParam));
            AddTransition(shr, neutral, (AnimatorConditionMode.NotEqual, 3f, WdShrSenderTypeParam));

            return sm;
        }

        private static void AddTransition(AnimatorState from, AnimatorState to,
            params (AnimatorConditionMode mode, float threshold, string parameter)[] conditions)
        {
            var t = from.AddTransition(to);
            t.hasExitTime = false;
            t.duration = 0f;
            foreach (var c in conditions)
            {
                t.AddCondition(c.mode, c.threshold, c.parameter);
            }
        }

        /// <summary>
        /// インジケーター用レイヤー3つ（Ext／Shr は近接度でスケール、World は SenderType==3 で表示）。
        /// </summary>
        private static void AddIndicatorLayers(AnimatorController controller)
        {
            AddIndicatorBlendLayer(controller, "WD Indicator Ext", "WdIndicatorExt", WdExtParam, 0.08f);
            AddIndicatorBlendLayer(controller, "WD Indicator Shr", "WdIndicatorShr", WdShrParam, 0.08f);

            var clipOff = MakeScaleClip("Ind_World_Off", "WdIndicatorWorld", 0f);
            var clipOn = MakeScaleClip("Ind_World_On", "WdIndicatorWorld", 0.06f);
            AssetDatabase.AddObjectToAsset(clipOff, controller);
            AssetDatabase.AddObjectToAsset(clipOn, controller);

            var sm = new AnimatorStateMachine
            {
                name = "WD Indicator World",
                hideFlags = HideFlags.HideInHierarchy,
            };
            var hidden = sm.AddState("Hidden");
            hidden.motion = clipOff;
            var shown = sm.AddState("Shown");
            shown.motion = clipOn;
            sm.defaultState = hidden;
            AssetDatabase.AddObjectToAsset(sm, controller);

            AddTransition(hidden, shown, (AnimatorConditionMode.Equals, 3f, WdExtSenderTypeParam));
            AddTransition(hidden, shown, (AnimatorConditionMode.Equals, 3f, WdShrSenderTypeParam));
            AddTransition(shown, hidden,
                (AnimatorConditionMode.NotEqual, 3f, WdExtSenderTypeParam),
                (AnimatorConditionMode.NotEqual, 3f, WdShrSenderTypeParam));

            controller.AddLayer(new AnimatorControllerLayer
            {
                name = "WD Indicator World",
                defaultWeight = 1f,
                stateMachine = sm,
            });
        }

        private static void AddIndicatorBlendLayer(AnimatorController controller, string layerName,
            string targetPath, string paramName, float maxScale)
        {
            var clip0 = MakeScaleClip($"Ind_{targetPath}_0", targetPath, 0f);
            var clip1 = MakeScaleClip($"Ind_{targetPath}_1", targetPath, maxScale);
            AssetDatabase.AddObjectToAsset(clip0, controller);
            AssetDatabase.AddObjectToAsset(clip1, controller);

            var tree = new BlendTree
            {
                name = $"Blend_{targetPath}",
                blendType = BlendTreeType.Simple1D,
                blendParameter = paramName,
                useAutomaticThresholds = false,
                minThreshold = 0f,
                maxThreshold = 1f,
            };
            tree.AddChild(clip0, 0f);
            tree.AddChild(clip1, 1f);
            AssetDatabase.AddObjectToAsset(tree, controller);

            var sm = new AnimatorStateMachine
            {
                name = layerName,
                hideFlags = HideFlags.HideInHierarchy,
            };
            var state = sm.AddState("Indicator");
            state.motion = tree;
            sm.defaultState = state;
            AssetDatabase.AddObjectToAsset(sm, controller);

            controller.AddLayer(new AnimatorControllerLayer
            {
                name = layerName,
                defaultWeight = 1f,
                stateMachine = sm,
            });
        }

        private static AnimationClip MakeScaleClip(string clipName, string targetPath, float scale)
        {
            var clip = new AnimationClip { name = clipName, frameRate = 60f };
            foreach (var axis in new[] { "x", "y", "z" })
            {
                var binding = new EditorCurveBinding
                {
                    path = targetPath,
                    type = typeof(Transform),
                    propertyName = "m_LocalScale." + axis,
                };
                clip.SetCurve(binding.path, binding.type, binding.propertyName, AnimationCurve.Constant(0f, 1f, scale));
            }
            return clip;
        }

        // ------------------------------------------------------------------
        // Modular Avatar コンポーネントの取り付け
        // ------------------------------------------------------------------
        private static void AttachModularAvatar(GameObject holder, AnimatorController controller, List<PartDef> activeParts, bool worldDrive)
        {
            var mergeAnimator = holder.AddComponent<ModularAvatarMergeAnimator>();
            mergeAnimator.animator = controller;
            mergeAnimator.layerType = VRCAvatarDescriptor.AnimLayerType.FX;
            mergeAnimator.pathMode = MergeAnimatorPathMode.Relative;
            mergeAnimator.matchAvatarWriteDefaults = true;

            var parameters = holder.AddComponent<ModularAvatarParameters>();
            foreach (var part in activeParts)
            {
                parameters.parameters.Add(new ParameterConfig
                {
                    nameOrPrefix = part.ParamName,
                    syncType = ParameterSyncType.Float,
                    localOnly = false,
                    saved = true,
                    defaultValue = NeutralParam,
                    hasExplicitDefaultValue = true,
                });
            }
            if (worldDrive)
            {
                // モード切替 Bool のみ同期パラメータとして登録する。
                // Receiver が書くパラメータ（WdExt／WdShr／_SenderType）は登録不要（ローカル専用）。
                parameters.parameters.Add(new ParameterConfig
                {
                    nameOrPrefix = WdModeParam,
                    syncType = ParameterSyncType.Bool,
                    localOnly = false,
                    saved = true,
                    defaultValue = 0f,
                    hasExplicitDefaultValue = true,
                });
            }

            // メニュー：サブメニュー 1 つ＋部位ごとの Radial Puppet
            // 表示名は Control.name ではなく GameObject 名が使われることを実機で確認したため、
            // オブジェクト名自体を表示名にする
            var menuRoot = new GameObject("Body Schema Calibration");
            menuRoot.transform.SetParent(holder.transform, false);
            menuRoot.AddComponent<ModularAvatarMenuInstaller>();

            var rootItem = menuRoot.AddComponent<ModularAvatarMenuItem>();
            rootItem.Control = new VRCExpressionsMenu.Control
            {
                name = "Body Schema Calibration",
                type = VRCExpressionsMenu.Control.ControlType.SubMenu,
            };
            // サブメニューの中身は子オブジェクトの MenuItem から取る（MA 公式ドキュメントの指定通り）。
            // プロパティ名は MenuSource、列挙型は SubmenuSource（2026-11-28 に公式ドキュメントと
            // MA ソースで確認。初版で書いた menuSource／MenuSource は綴り違いだった）
            rootItem.MenuSource = SubmenuSource.Children;

            foreach (var part in activeParts)
            {
                var itemObj = new GameObject(part.Key);
                itemObj.transform.SetParent(menuRoot.transform, false);
                var item = itemObj.AddComponent<ModularAvatarMenuItem>();
                item.Control = new VRCExpressionsMenu.Control
                {
                    name = part.DisplayName,
                    type = VRCExpressionsMenu.Control.ControlType.RadialPuppet,
                    // Radial の値が固定できない問題への対処（本人の指摘）：
                    // メインの Parameter には指定せず、Rotation（subParameters[0]）のみに指定する
                    subParameters = new[]
                    {
                        new VRCExpressionsMenu.Control.Parameter { name = part.ParamName },
                    },
                };
            }

            if (worldDrive)
            {
                var wdObj = new GameObject("WorldDrive");
                wdObj.transform.SetParent(menuRoot.transform, false);
                var wdItem = wdObj.AddComponent<ModularAvatarMenuItem>();
                wdItem.Control = new VRCExpressionsMenu.Control
                {
                    name = "World Drive",
                    type = VRCExpressionsMenu.Control.ControlType.Toggle,
                    parameter = new VRCExpressionsMenu.Control.Parameter { name = WdModeParam },
                    value = 1f,
                };
            }
        }

        private static string Fmt(Vector3 v) => $"({v.x:0.######}, {v.y:0.######}, {v.z:0.######})";

        private static string GetPath(Transform t, Transform root)
        {
            var parts = new List<string>();
            var cur = t;
            while (cur != null && cur != root)
            {
                parts.Add(cur.name);
                cur = cur.parent;
            }
            parts.Reverse();
            return string.Join("/", parts);
        }
    }
}

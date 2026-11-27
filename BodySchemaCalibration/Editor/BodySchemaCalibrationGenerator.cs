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

namespace PARATAP.BodySchemaCalibration.Editor
{
    /// <summary>
    /// ビルド時の生成処理本体。
    /// 方式は検証A系で確定した VRC Scale Constraint 方式：
    /// 非 Humanoid ダミーのスケールを FX レイヤーで駆動し、制約で Humanoid ボーンへ伝える。
    /// Scale Offset は「対象ボーンを除く祖先チェーンの localScale 積」で計算する
    /// （検証A-2：前腕 1.245312、検証B-0：下腿 1.344 の2実測で裏付け済み）。
    /// </summary>
    public static class BodySchemaCalibrationGenerator
    {
        private const string LogPrefix = "[BodySchemaCalibration]";
        private const string HolderName = "BodySchemaCalibration";
        private const string GeneratedFolder = "Assets/BodySchemaCalibration_Generated";
        private const float RatioMin = 0.7f;   // 収縮端（2026-11-27 決定：文献の 0.6 ではなく実機確認済みの 0.7）
        private const float RatioMax = 1.4f;   // 伸長端
        private const float NeutralParam = 3f / 7f; // パラメータ値で 1.0 倍になる位置（0.7→1.4 の線形補間）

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

            var controller = BuildController(activeParts);
            AttachModularAvatar(holder, controller, activeParts);

            Debug.Log($"{LogPrefix} 生成完了: 部位 {activeParts.Count} 件、補償 {(setting.compensateEndSize ? "あり" : "なし")}");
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
        // Animator Controller の生成
        // 部位ごとに 1 レイヤー、1D Blend Tree（0→0.7倍 / 3/7→1.0倍 / 1→1.4倍）。
        // クリップは検証Aの教訓に従い、t=0 と t=1 の両方にキーが入り長さ 1 秒になる形で作る
        // （AnimationCurve.Constant(0, 1, v) がこれを満たす）。
        // ------------------------------------------------------------------
        private static AnimatorController BuildController(List<PartDef> activeParts)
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

            foreach (var part in activeParts)
            {
                controller.AddParameter(part.ParamName, AnimatorControllerParameterType.Float);

                var clip070 = MakeScaleClip($"Scale_{part.Key}_070", part.DummyName, RatioMin);
                var clip100 = MakeScaleClip($"Scale_{part.Key}_100", part.DummyName, 1f);
                var clip140 = MakeScaleClip($"Scale_{part.Key}_140", part.DummyName, RatioMax);
                AssetDatabase.AddObjectToAsset(clip070, controller);
                AssetDatabase.AddObjectToAsset(clip100, controller);
                AssetDatabase.AddObjectToAsset(clip140, controller);

                var blendTree = new BlendTree
                {
                    name = $"Blend_{part.Key}",
                    blendType = BlendTreeType.Simple1D,
                    blendParameter = part.ParamName,
                    useAutomaticThresholds = false,
                    minThreshold = 0f,
                    maxThreshold = 1f,
                };
                blendTree.AddChild(clip070, 0f);
                blendTree.AddChild(clip100, NeutralParam);
                blendTree.AddChild(clip140, 1f);
                AssetDatabase.AddObjectToAsset(blendTree, controller);

                var layer = new AnimatorControllerLayer
                {
                    name = $"BodyCalib {part.Key}",
                    defaultWeight = 1f,
                    stateMachine = new AnimatorStateMachine
                    {
                        name = $"BodyCalib {part.Key}",
                        hideFlags = HideFlags.HideInHierarchy,
                    },
                };
                var state = layer.stateMachine.AddState("Scale");
                state.motion = blendTree;
                layer.stateMachine.defaultState = state;
                AssetDatabase.AddObjectToAsset(layer.stateMachine, controller);

                // ベースレイヤー（index 0）は CreateAnimatorControllerAtPath が作るため、2 部位目以降は追加になる
                if (controller.layers.Length == 1 && controller.layers[0].name == "Base Layer" && activeParts.IndexOf(part) == 0)
                {
                    var layers = controller.layers;
                    layers[0] = layer;
                    controller.layers = layers;
                }
                else
                {
                    controller.AddLayer(layer);
                }
            }

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
            return controller;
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
        private static void AttachModularAvatar(GameObject holder, AnimatorController controller, List<PartDef> activeParts)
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

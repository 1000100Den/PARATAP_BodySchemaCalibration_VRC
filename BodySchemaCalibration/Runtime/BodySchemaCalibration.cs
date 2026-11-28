using UnityEngine;

namespace PARATAP.BodySchemaCalibration
{
    /// <summary>
    /// 身体図式キャリブレーション用アバター側非破壊コンポーネント（設定用）。
    /// このコンポーネント自体は実行時には何もせず、NDMF プラグインがビルド時に
    /// クローン側へ Scale Constraint・ダミー・FX レイヤー・メニューを生成し、
    /// 生成後にクローン側からこのコンポーネントを除去する。元のアバターは変更されない。
    /// なお、アップロード画面（ビルド前）では SDK がシーン上のアバターを走査するため
    /// 「removed by the client」の警告にこのコンポーネント名が出るが、これはビルド前の
    /// 表示であり、ビルド後のアバターには残らない（除去は診断ログで確認できる）。
    /// </summary>
    [AddComponentMenu("PARATAP/Body Schema Calibration")]
    [DisallowMultipleComponent]
    public class BodySchemaCalibration : MonoBehaviour
    {
        [Header("対象部位")]
        public bool enableForearmR = true;
        public bool enableForearmL = true;
        public bool enableLowerLegR = true;
        public bool enableLowerLegL = true;

        [Header("末端の大きさ補償")]
        [Tooltip("有効にすると、前腕の伸縮に対して手、下腿の伸縮に対して足の大きさが変わらないよう補償する")]
        public bool compensateEndSize = true;

        [Header("ワールド駆動モード（検証C-0）")]
        [Tooltip("有効にすると、右前腕にワールド側 Contact Sender から駆動するための Receiver とワールド駆動レイヤー、確認用インジケーターを生成する。右前腕が無効な場合は生成されない")]
        public bool enableWorldDrive = false;
    }
}

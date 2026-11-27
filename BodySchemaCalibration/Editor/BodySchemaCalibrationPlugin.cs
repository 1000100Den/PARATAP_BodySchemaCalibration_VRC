using nadena.dev.ndmf;
using PARATAP.BodySchemaCalibration.Editor;

[assembly: ExportsPlugin(typeof(BodySchemaCalibrationPlugin))]

namespace PARATAP.BodySchemaCalibration.Editor
{
    /// <summary>
    /// NDMF プラグイン。Modular Avatar の処理より前に実行され、
    /// 設定用コンポーネントを読み取ってクローン側へ実体（制約・ダミー・MA コンポーネント群）を生成する。
    /// </summary>
    public class BodySchemaCalibrationPlugin : Plugin<BodySchemaCalibrationPlugin>
    {
        public override string QualifiedName => "jp.paratap.body-schema-calibration";
        public override string DisplayName => "PARATAP Body Schema Calibration";

        protected override void Configure()
        {
            InPhase(BuildPhase.Generating)
                .BeforePlugin("nadena.dev.modular-avatar")
                .Run("Generate body schema calibration", ctx =>
                {
                    BodySchemaCalibrationGenerator.Run(ctx);
                });
        }
    }
}

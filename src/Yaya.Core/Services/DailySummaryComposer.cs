namespace Yaya.Core.Services;

/// <summary>
/// 【已过时·旧口径】每日复盘文案生成（纯函数，可单测）。
/// 生产链路**不再调用**：现由 <see cref="RuleReportWriter"/> 输出三句话
/// （时长 / 最强时段 / 明天第一个动作），与 SRS FR-06 一致。
/// 本类口径为「时长 / 建议 / 纠正回执」，仅保留作对照，勿新增调用（见 docs/decisions/ADR-0001）。
/// 产品红线仍然有效：复盘必须短——固定三句话，一句话一个信息点。
/// </summary>
[Obsolete("旧口径（时长/建议/纠正回执），生产已改用 RuleReportWriter；仅为对照保留，勿新增调用。见 docs/decisions/ADR-0001。")]
public static class DailySummaryComposer
{
    public static string Compose(int focusedMinutes, int distractedMinutes, int correctionCount)
    {
        var first = $"今天有效学习约 {focusedMinutes} 分钟，游离约 {distractedMinutes} 分钟。";

        var second = distractedMinutes > focusedMinutes
            ? "游离时间超过了学习时间，明天可以试试先收起跑偏的应用。"
            : "学习节律保持得不错，继续保持哦。";

        var third = correctionCount > 0
            ? $"今天你纠正了我 {correctionCount} 次，我会慢慢学懂你的习惯。"
            : "今天没有纠正记录，说明我的判断基本合你心意。";

        return first + second + third;
    }
}

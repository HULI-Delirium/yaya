# 架构说明（ARCHITECTURE）

## 1. 分层与依赖

```
┌─────────────────────────┐         ┌──────────────────────────┐
│       Yaya.App          │         │     Yaya.Core.Tests      │
│  WPF / 托盘 / 宠物窗     │         │  xUnit，仅引用 Core       │
│  采集循环 + 番茄钟服务    │         │  状态机 / 映射表 / 聚合 / │
│  （DispatcherTimer）     │         │  DB 的行为契约测试        │
└───────────┬─────────────┘         └───────────┬──────────────┘
            │ 项目引用                           │ 项目引用
            ▼                                   ▼
        ┌──────────────────────────────────────────┐
        │               Yaya.Core                  │
        │  纯 C#，TargetFramework=net8.0            │
        │  Monitoring: 三态状态机 / 进程名映射 / 选项 │
        │  Storage:    YayaDb（Microsoft.Data.Sqlite）│
        │  Services:   复盘聚合器 / IReportWriter   │
        └──────────────────────────────────────────┘
```

铁律：Core 不引用 WPF/WinForms/Win32，不启动定时器，不做 IO（除 SQLite）；
一切平台相关代码（托盘、P/Invoke、Dispatcher）只允许存在于 App 层。
Core 的任何行为变更必须伴随 `Yaya.Core.Tests` 中的单元测试。

## 2. 采集边界（隐私红线，不可逾越）

| 采集 | 方式 | 说明 |
| --- | --- | --- |
| 前台窗口标题 | `GetForegroundWindow` + `GetWindowText`（只读） | 不读 URL、不读进程路径、不枚举窗口内容 |
| 前台进程名 | `GetWindowThreadProcessId` → `Process.ProcessName`（只读元数据） | 仅用于类别映射，不枚举进程、不读模块/路径 |
| 键鼠空闲时长 | `GetLastInputInfo` 系统级计数差 | 不记录按键内容、不装键盘钩子 |

**不截屏、不读摄像头、不读麦克风。** 数据只写本机 SQLite。

### 2.1 分类解析（2026-10-29 实施）

解析顺序（先命中先返回）：

1. **用户进程规则**（`rules.json`，同组按列表顺序）；
2. **用户标题规则**（默认仅浏览器，可勾「所有窗口」）；
3. **内置进程表**（`AppCatalog`，含 `DeepSeek Harness → Utility`）；
4. **内置站点词表**（`SiteCatalog`，仅浏览器宿主，标题清洗后按词长降序）；
5. 浏览器兜底 → `Unknown`；
6. 其他未知 → `Unknown`。

红线与约定：

- 只读进程名 + 标题文本，**不读 URL、不读页面内容、不做域名识别**；
- **芽芽自己的窗口不计入分类**：点桌宠/设置/记录/浮层后不覆盖上一个外部前台，
  否则「把刚才的应用设为…」永远只能抓到 `Yaya.App`；
- **窗口选择器（仅用户主动）**：点击「选择窗口…」时一次性 `EnumWindows` 读取可见窗口标题，
  仅内存显示，不写日志、不落库；规则只保存用户确认的进程名/关键词；绝不后台枚举；
- 站点词只认站名，不猜语义（标题没有站名就 `Unknown`，让用户补规则）；
- `rules.json` 在 `%LOCALAPPDATA%\Yaya\`，版本化、原子写、损坏降级；**只存用户输入的字符串**，
  不存标题/路径/URL；
- 「不打扰」（`Ignore`）映射 `Unknown`：不计入专注，也不触发轻问；
- 分类结果 `ClassificationResult` 带来源/规则 Id/站点/原因，UI 可见；原因（含规则值/进程名）
  **不进日志**。

**日志口径**：常规 Info/Debug 只记进程名、类别、来源、规则 Id、空闲毫秒；
**窗口标题默认不写日志**。仅当用户在设置里显式开启「诊断日志」（`DiagnosticLogging`，默认 false）
时才写入截断后的标题；标题永不落库、不导出、不进提醒气泡。

## 3. 三态状态机（`FocusStateMachine` v2，纯逻辑可单测）

状态：`Focused`（有效学习） / `Distracted`（游离） / `Uncertain`（不确定）。
输入：`Observation(AppCategory 类别, long 空闲毫秒数, PomodoroPhase 番茄钟相位)`——Core 只消费抽象信号，不认识具体窗口；时钟使用注入的 `TimeProvider`（测试拨 FakeClock，无 Thread.Sleep）。

判定决策表（`Evaluate` 内按序先命中先生效）：

| # | 条件 | 判定 | 询问 |
| --- | --- | --- | --- |
| R1 | 微重启窗口内 | Uncertain | 不询问 |
| R2 | 前台类别刚切换 < 宽限期 | Uncertain（防 Alt-Tab 路过误判） | 不询问 |
| R3 | Study / Utility 且空闲 < 阈值 | Focused | 不询问 |
| R4 | Entertainment / Social 且相位 ≠ Break | Distracted | 新进入时询问* |
| R5 | Study / Utility 且空闲 ≥ 阈值（信号冲突） | Uncertain | 不询问 |
| R6 | Break 相位 + 娱乐/社交（合法休息） | Uncertain | 不询问 |
| R7 | 其他（Unknown 等信号不足） | Uncertain | 不询问 |

* 询问门控：`ShouldNudge` 仅当「新进入 Distracted」∧「同类询问距上次 ≥ NudgeCooldownMinutes」。
产品红线"低置信度不打扰" = Uncertain 永不询问 + 微重启窗口静默。v2 起不再使用数值置信度，低置信由 Uncertain 表达。

**番茄钟相位**由 App 的 `PomodoroService` 动态供给（`Func<PomodoroPhase>` 注入 `MonitoringLoop`，未开启时恒为 `None`）。Break 相位内娱乐/社交合法（R6），相位翻转带来两条迁移路径：**游离中进入休息 → Uncertain（翻案、停止打扰）**；**休息结束回专注相位 → 恢复正常判定（同类冷却照常生效）**。

阈值全部集中在 `FocusStateMachineOptions`（可配置，set 时校验 > 0，非法值立即抛异常）：

```csharp
IdleThresholdMilliseconds       = 120_000   // TODO(校准)：空闲阈值（学习窗口超时视为冲突）
CategorySwitchGraceMilliseconds = 8_000     // TODO(校准)：前台切换宽限期
NudgeCooldownMinutes            = 10        // TODO(校准)：同类询问冷却
MicroRestartMinutes             = 2         // TODO(校准)：逃避后的微重启窗口
```

校准流程：改默认值或注入新 Options → `dotnet test` 全绿 → 真实场景观察一周 → 提交（conventional commits）。

用户纠正（均返回 `CorrectionRecord` 纯数据，由调用方落库 corrections 表，状态机保持零 IO）：

- `MarkAsValid`（刚才算有效）→ 回退 `Focused`，并结束微重启窗口；
- `MarkEscape`（逃避）→ 进入微重启窗口（`InMicroRestart` 可供 UI 显示"重新开始"），窗口内不询问。

输出：`Evaluate` 返回 `FocusTransition(From, To, ShouldNudge, NudgeKind?)`；`StateChanged` 事件供 UI 播放动画。

## 4. SQLite 三张表（草案 v1）

结构事实来源是 `YayaDb.SchemaSql`；改表必须同步此文档并跑通 `YayaDbTests`。
约定：时间戳存 ISO 8601 UTC 字符串；复盘按本地日期一行；会话 ID = 每次应用启动生成的 Guid（N 格式）。

```sql
CREATE TABLE IF NOT EXISTS events (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp_utc TEXT    NOT NULL,     -- 观测时刻（ISO 8601 UTC）
    app_category  TEXT    NOT NULL,     -- Study / Utility / Entertainment / Social / Unknown
    session_id    TEXT    NOT NULL,     -- 本次应用运行的会话 ID
    state         TEXT    NOT NULL,     -- Focused/Distracted/Uncertain 迁移；
                                        -- 'AppExit'（退出事件行，截断复盘尾段）；
                                        -- 'PomodoroFocusCompleted'/'PomodoroBreakCompleted'/'PomodoroAborted'
    idle_seconds  REAL    NOT NULL      -- 当时键鼠空闲秒数
);
CREATE INDEX IF NOT EXISTS idx_events_timestamp ON events(timestamp_utc);
CREATE INDEX IF NOT EXISTS idx_events_session ON events(session_id);

CREATE TABLE IF NOT EXISTS corrections (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp_utc   TEXT    NOT NULL,
    original_state  TEXT    NOT NULL,   -- 芽芽的原判断
    corrected_state TEXT    NOT NULL,   -- 纠正后的状态
    kind            TEXT    NOT NULL,   -- CountAsValid / Escape（UserCorrectionKind）
    app_category    TEXT    NOT NULL,   -- 被纠正时的标题类别
    note            TEXT                -- 用户备注（可空）
);

CREATE TABLE IF NOT EXISTS daily_summary (
    date               TEXT PRIMARY KEY,  -- 本地日期 yyyy-MM-dd
    focused_minutes    INTEGER NOT NULL DEFAULT 0,
    distracted_minutes INTEGER NOT NULL DEFAULT 0,
    correction_count   INTEGER NOT NULL DEFAULT 0,
    summary_text       TEXT    NOT NULL,  -- 三句话展示文本（IReportWriter 产出）
    created_at_utc     TEXT    NOT NULL,
    report_json        TEXT               -- DailyReportData 序列化（各版写出器的稳定输入）
);
```

一键清空 = `DELETE FROM` 三张表 + `VACUUM`，保留表结构（`YayaDb.ClearAllData()`）。

## 5. 每日复盘（产品红线：必须短，三句话）

打开入口：**每天首次启动**（当日报告已生成则安静不弹）与托盘"今日复盘"。
缓存语义：当天缓存 `report_json` 的 `AggregationVersion` ≥ 当前版本才直接读，**同一天不重复聚合**；
旧口径缓存（版本 1）忽略并重算，当日重算后落库覆盖；当日 24 点后的新 events 归次日。

聚合口径（`DailyReportAggregator`，纯函数；`GetEventsForDate` 含次日首行，时区参数化便于测试）：

- **有效专注分钟**：本地日界 00:00–24:00 内 `Focused` 驻留段之和。段长 = 下一事件行时间戳 − 本行；**退出事件行（`AppExit`，MonitoringLoop 退出时写入）截断尾段**，关机后的时间不会算进专注；尾段无后续行时：**历史日截止到当日 24:00；当日报告传入 `asOf`（生成时刻）截到此刻**，绝不把「现在到 24:00」算成专注；跨零点段按 00:00 切开各归各日。
- **纠正口径**：`corrections` 中 `CountAsValid` 时刻起记 Focused 段（截到下一事件行，**单段封顶 30 分钟**，防手滑刷数）；`Escape` 不反向扣分；`correction_count` 计当日全部纠正。
- **最强时段**：对齐 30 分钟窗（00:00–00:30、00:30–01:00…）内专注分钟最多者，**并列取最早**；当日无专注为 null。
- **明天建议**：最强窗后的第一个 Focused 段起点 T（建议分钟 = 该段时长，夹紧 5–60）；找不到则默认"开始时先做最难的 12 分钟"（T=null，12 分钟）。

展示链：`DailyReportData`（结构化聚合结果）→ `IReportWriter.Write` → 恰好三句（硬约束测试）。
`RuleReportWriter`（规则模板）与 `LlmReportWriter`（可选、默认关闭）实现同一接口，聚合与 UI 均不感知。
结构化结果以 JSON 落 `daily_summary.report_json`，是规则版与 LLM 版共同的稳定输入；
`AggregationVersion` 只用于缓存口径迁移（不进入 LLM 请求、不展示）。

**LLM 请求体白名单（写死，不得扩字段）**：仅 1 个日期 + 7 个聚合数值字段——
`focusedMinutes` / `peakWindowStart` / `peakWindowEnd` / `adviceStartTime` / `adviceMinutes` /
`distractedMinutes` / `correctionCount`；窗口标题、进程名、事件明细与时间线一律不出机。
扩字段必须同时改本节与 `LlmReportWriter` 并补测试。

## 6. 资源红线与已知取舍

资源红线（实测验收见交付清单）：常驻内存 ≤ 300MB、CPU ≤ 1%。达标设计：
采集循环为 2 秒一次的 DispatcherTimer（UI 线程），单轮仅数次 µs 级 P/Invoke + 字典查找 + 状态机求值；
events/corrections 只在状态迁移、纠正与番茄完成/中断时写入（稳态零 I/O）；
无增长型内存缓存；`MonitoringLoop.Dispose`（写退出事件行）停表退订，App 退出依序释放。
UI 窗口生命周期：设置窗按需创建（`_settingsWindow`），关闭后再次打开会新建窗口，
避免对已关闭的 WPF Window 调用 `Show`；`DispatcherUnhandledException` 记录日志并提示，不再静默闪退。
规则行模板里的 `Run.Text` 显式 `Mode=OneWay`：只读属性 + Run.Text 默认 TwoWay 会在有规则时抛
`XamlParseException`（2026-10-29 日志确认并修复）。

**美术资源与表现（art-v2，App 层）**：宠物 8 张（6 张状态图 + `pet_sleep` + `pet_water`）仍由
`PetAssets` 三级回退（磁盘 > 内嵌 > 矢量占位）。睡姿/浇水是**覆盖层**，不进入 Core 状态机：
`PetVisualState.Sleep/Water` 只用于取图；`PetViewModel` 按「Alert（隐藏）> 番茄休息浇水 >
无番茄且 23:00–7:00 睡姿」选覆盖图，1 分钟定时器跨点切换，`PetWindow` 用独立 `Image` 淡入淡出，
不改姿态组。空态 `empty_no_record` / `empty_no_history` / `empty_hidden` 与周卡背景
`week_card_bg` 作为 WPF `Resource` 内嵌；exe/窗口/托盘图标为多尺寸 `app.ico` / `tray.ico`。
番茄自然完成先切 Break 再发 `FocusCompleted`，避免 `StartBreak` 在 Focus 相位内触发
`Interrupted` 而多写一条 `PomodoroAborted`。

一键清空日志：`ClearLogFiles` 先 `Log.CloseAndFlush()` 释放 Serilog 文件句柄，再删
`yaya-*.log`，`finally` 重建 logger；失败时返回 false，UI 明确提示「数据已清空、日志未删」
并给出退出后手删路径，不把锁文件失败伪装成成功。

**NFR 已在参考硬件上验证通过**（2026-10 发布演练）：AMD R7 9700X / Win11 专业版 / 32GB，
单文件 exe 纯挂机 30 分钟：CPU 均值 0.56%（≤1%）、私有内存均值 140MB、工作集峰值 255.9MB（≤300MB）。
数据出处与证据链：`docs/release-drill-2026-10.md` §5 与 `docs/drill/teammate-soak-2026-10-21.csv`
（30 点均值 0.5557%≈0.56%；双机对照，判定以常规配置机器为准；
老核显机器因 WPF 动画软渲染出现 9.47% 属硬件代差，非代码缺陷，优化决策已取消）。

- 前台切换宽限期已实现（`CategorySwitchGraceMilliseconds`）；连续 N 次一致样本才迁移的状态滞回仍是 TODO。
- 进程名映射表、浏览器站点词表与用户自定义规则已实现（`AppCatalog` / `SiteCatalog` /
  `AppClassifier` + `rules.json`）；「从 corrections 自动学习」仍不做（只建议、不自动，防悄悄改判定）。
- 番茄钟已接入（`PomodoroService` → 相位注入）；时长设置存 settings.json；「明天开始」为单次覆盖不回写默认。
- 复盘当日缓存冻结；若未来需要"当日二次聚合"，再加失效策略（TODO）。
- App 单进程单 UI 线程写库；若未来 tick 变重或加后台服务，再评估 PeriodicTimer + WAL。

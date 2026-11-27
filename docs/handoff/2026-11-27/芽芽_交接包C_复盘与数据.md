# 芽芽 · 交接包 C｜复盘与数据（日聚合口径 · 三句话与 LLM · SQLite 三表与导出）

> 接手人：________（组员 C）　｜　交接日：2026-11-27　｜　仓库：`D:\dev\yaya` @ `9d438b2`
> 你领 **3 个块**：日聚合口径、三句话与 LLM、SQLite 三表与导出。
> 一句话：你负责「一天结束时，芽芽能说出什么、又只把什么留在本机」——用户能看到的全部数字，和所有出机边界，都在你这。

---

## 0　十分钟上手

```bash
cd D:\dev\yaya
dotnet test                            # 期望：139 通过，0 失败
dotnet run --project src/Yaya.App      # 打开「今日复盘」看三句话
```

数据落点：`%LOCALAPPDATA%\Yaya\`（`yaya.db`、`settings.json`、`rules.json`、`logs\yaya-*.log`）。

**先读这四份**（约 40 分钟）：
1. `ARCHITECTURE.md` §4（三张表）、§5（复盘口径，产品红线：必须短、三句话）
2. `docs/design/SRS-V0.3修订对照与回填稿.md` §SRS-04（FR-10 周报口径）
3. 本文件 §4 契约
4. SRS V0.2 的 FR-06（晚间复盘）、FR-07（数据管理）、FR-09（LLM）

---

## 1　你负责什么

| 块 | PPT 第 9 页原文 | 实际落点 | 现状 |
| --- | --- | --- | --- |
| 日聚合口径 | `Core/Reports/*`（Aggregator） | `src/Yaya.Core/Services/`：`DailyReportAggregator` `DailyReportData` `WeeklyReportAggregator` `WeeklyReportData` `WeeklyReportOptions` | ✅ 54 例绿 |
| 三句话与 LLM | `IReportWriter`、`OutputGuard` | 同目录：`IReportWriter` `RuleReportWriter` `LlmReportWriter` `LlmSettings` `OutputGuard` `ReportWriterFactory` `DailySummaryComposer` | ✅ 已实现（含 5s 超时回退） |
| SQLite 三表与导出 | `Core/Data/*` | `src/Yaya.Core/Storage/`：`YayaDb` `EventRow` `CorrectionRow` `DailySummaryRow` `FullCorrectionRow`；`src/Yaya.App/Services/DataExporter.cs` | ✅ 已实现 |

### 1.1 PPT 名称 ↔ 实际文件

| PPT 写的 | 实际 |
| --- | --- |
| `Core/Reports/*` | `src/Yaya.Core/Services/*`（没有 `Reports` 目录） |
| `Core/Data/*` | `src/Yaya.Core/Storage/*` |
| `Aggregator` | `DailyReportAggregator`（静态类，纯函数） |
| `IReportWriter` | 同名接口，两个实现：`RuleReportWriter`（在用）、`LlmReportWriter`（可选） |

### 1.2 不在你范围内（别改）

- 分类、三态、门控 → **B**
- 采样、日志、打包、性能 → **D**
- 窗口、托盘、界面布局、月历/热力的**控件** → **A**（你负责数据接口，A 负责画）
- 界面侧的"什么时候生成/什么时候读缓存"在 `App.xaml.cs`（A 的领地），你只提供可测的纯函数与判定条件。

---

## 2　现状（可直接验证）

### 2.1 三张表（`YayaDb.SchemaSql`，`public const`，改它 = 全组返工）

```sql
events(id INTEGER PK AUTOINCREMENT, timestamp_utc TEXT, app_category TEXT,
       session_id TEXT, state TEXT, idle_seconds REAL)
-- idx_events_timestamp(timestamp_utc), idx_events_session(session_id)

corrections(id INTEGER PK AUTOINCREMENT, timestamp_utc TEXT, original_state TEXT,
            corrected_state TEXT, kind TEXT, app_category TEXT, note TEXT)

daily_summary(date TEXT PK, focused_minutes INT, distracted_minutes INT,
              correction_count INT, summary_text TEXT, created_at_utc TEXT,
              report_json TEXT)
```

- 时间一律 **ISO 8601 UTC**；查询按**本地日界**换算（`TimeZoneInfo`）。
- SQLite **不建物理外键**，靠本地日期 + 时间窗口聚合。
- `daily_summary` 一天一行，`SaveDailyReport` 走 upsert（同日覆盖）。
- **库里没有标题字段，也没有进程名字段** —— 这是红线，不是"暂时没加"。

### 2.2 事件行的语义（最容易写错的地方）

`events` 一行代表「**它前面那一段状态的结束时刻**」，不是"这一刻在干什么"。所以聚合是把相邻两行之间的时间差当作前一段的驻留时长。第一行没有前一段，最后一段延伸到 `cutoff`。

### 2.3 聚合口径（`DailyReportAggregator.Aggregate`）

```csharp
public static DailyReportData Aggregate(
    IReadOnlyList<EventRow> events,
    IReadOnlyList<CorrectionRow> corrections,
    DateOnly date,
    TimeZoneInfo timeZone,
    DateTimeOffset? asOfUtc = null);   // 当日生成传 now；历史日传 null
```

产物：

```csharp
public sealed record DailyReportData(
    DateOnly Date, int FocusedMinutes,
    TimeSpan? PeakWindowStart, TimeSpan? PeakWindowEnd,   // 最强 30 分钟对齐窗；无有效专注为 null
    TimeOnly? AdviceStartTime,                            // 明天第一个动作的起点
    int AdviceMinutes,                                    // 建议番茄分钟数：5–60，默认 12
    int DistractedMinutes, int CorrectionCount)
{
    public const int CurrentVersion = 2;
    public int AggregationVersion { get; init; } = 1;     // 旧缓存默认 1
}
```

- `asOfUtc`：当日生成时**截到此刻**，不把「现在到 24:00」算成专注；`asOf` 晚于日界则仍按日界。
- 纠正段上限 30 分钟（`CorrectionSegmentCapMinutes`），防止一次纠正在一天里被放大。
- `AdviceMinutes` 夹在 5–60，默认 12。

**缓存版本语义**：`1` = 尾段兜底到日界（旧）；`2` = 当日生成时截到 `asOf`。App 侧四处判断 `cached.AggregationVersion < CurrentVersion` 就重算，实测「旧缓存 350 分钟 → 重算 0」。这段判断在 `App.xaml.cs`（约 903 / 1014 / 1091 / 1225 行），**不要动**，你只保证聚合产物版本号正确。

### 2.4 三句话（产品红线：恰好三句）

- 判定方式：**数「。」**（测试里就是这么断言的）。
- 在用实现 `RuleReportWriter.Write(DailyReportData)`，三形态：
  1. 正常：`今天有效专注 X 分钟。最强时段 hh:mm–hh:mm，{鼓励}。明天 HH:mm 先做最难的 N 分钟。`
  2. 有专注无起点：第三句退化为「明天开始时先做最难的 12 分钟。」
  3. 空数据 / 全天游离：`今天还没有有效专注记录。最强时段还没诞生，别在意。明天开始时先做最难的 12 分钟。`
- 第二句按量级换口吻（≥60 分钟「那个状态值得复制」/ 否则「开局不错」），避免 7 天同一句话。

**注意一处口径分裂（技术债，见 §3 P1-1）**：另有一个 `DailySummaryComposer.Compose(focused, distracted, correctionCount)`，同样输出三句，但口径是「时长 / 建议 / 纠正回执」，**目前只有测试在用，生产链路没调用**。

### 2.5 LLM 版（FR-09，默认关闭）

- `LlmSettings`：`IsEffectivelyEnabled` 要求 `enabled && https && 非 localhost`（`LlmSettingsTests` 6 例）。
- 请求体**只含 8 个键 = 1 个日期 + 7 个聚合字段**（Date / FocusedMinutes / PeakWindowStart / PeakWindowEnd / AdviceStartTime / AdviceMinutes / DistractedMinutes / CorrectionCount）——PPT 说的「1+7 白名单」。
- 超时 `5s`；`OutputGuard` 二次校验：总长 ≤120 字、禁词表（焦虑/抑郁/失败/垃圾/废/差劲/强迫症/诊断/病情），任一不过 → **整体回退规则模板**。
- `ReportWriterFactory.Create(settings)` 决定用哪个写出器；断网/超时/校验失败都不抛到 UI。

### 2.6 导出（FR-07）

`DataExporter.BuildJson(db, settings, rules)` 的 payload：

```json
{ "exportedAtUtc": "...", "events": [...], "corrections": [...],
  "dailySummaries": [...], "rules": [...], "rulesVersion": 1, "settings": {...} }
```

- `settings.Llm.ApiKey` 被显式置空（红线）。
- 另有 `BuildDailySummaryCsv`（日报表 CSV）。
- 导出是**用户显式触发**（菜单项），不自动上传、不定时上传。

### 2.7 周报（FR-10，SRS V0.4）

```csharp
public static WeeklyReportData Aggregate(
    IReadOnlyList<EventRow> weekEvents,
    IReadOnlyList<DailyReportData?> weekDailyReports,  // 周一→周日 7 个，缺日 null
    DateOnly weekStart, TimeZoneInfo timeZone, WeeklyReportOptions? options = null);

public sealed record WeeklyReportData(DateOnly WeekStart, int TotalFocusedMinutes,
    int FocusedDays, int PomodorosCompleted, TimeOnly? AdviceStartTime, int AdviceMinutes);
```

- 自然周（周一起）；专注分钟与专注天数来自**日聚合**（缺日按 0），番茄数来自 **events**（`PomodoroFocusCompleted`，`Aborted` 不计）。
- 纯本地规则，永不联网、不接 LLM；同日重复打开读内存缓存。

### 2.8 当前证据

- `dotnet test` **139/139 全绿**（2026-11-27）。
- C 包相关 **54 例**：`DailyReportAggregatorTests` 14、`LlmReportWriterTests` 14、`YayaDbTests` 7、`WeeklyReportAggregatorTests` 6、`LlmSettingsTests` 6、`DailySummaryComposerTests` 4、`RuleReportWriterTests` 3。
- 实测：干净机第 6 步「复盘三句、周报 7 节点、断网正常、秒开」。

---

## 3　还缺什么（按此顺序）

### P0-1　导出脱敏核对（第 9 页验收硬指标，约 0.5 天）

第 9 页验收写的是「导出脱敏核对」，仓库里**没有核对记录**。

1. 写一份 `导出内容说明.md`（放 `docs/`），逐段列出 JSON 的 7 个顶层键、每个表的列、以及"**不含**哪些字段"（窗口标题、进程名、URL、键盘/屏幕内容）。
2. 加一次机械化核对：临时脚本或测试，导出后断言
   - `settings.llm.apiKey` 为空串；
   - 任一 `events[].*` 键名不在 `{timestamp_utc, app_category, session_id, state, idle_seconds}` 之外；
   - 全文不出现 `window`、`title`、`process` 三个词（大小写不敏感）。
3. 说明一件用户会问的事：导出文件**包含用户自建规则的原文**（`rules[].value`，是用户自己输入的字串）。这是设计如此，但必须写进说明，别让它变成"偷偷导出进程名"的误会。

> 为什么没放进 `dotnet test`：`DataExporter` 在 App 层，测试项目只引 Core。**已拍板（ADR-0001 决策 3）：不新建 `tests/Yaya.App.Tests`**，就按上面第 2 条做一次性脚本核对 + 人工清单；谁提出"顺手加个测试项目"一律打回。

### P0-2　旧缓存重算的「1 次」证据（第 9 页验收项，约 0.5 天）

现状：重算逻辑在 `App.xaml.cs`，实测过一次（350→0），但没有可复现步骤。

1. 写清复现步骤（放 `docs/`）：造一条 `AggregationVersion=1` 的 `daily_summary` → 启动 → 断言重新生成且版本变 2。
2. 把「该不该重算」抽成**可测纯函数**（放 Core，例如 `DailyReportCache.NeedsRecompute(int cachedVersion)`），补 3 例测试（1→true、2→false、0/缺失→true）。`App.xaml.cs` 那四处调用点**属 A 的领地**，你只提供函数，改调用由 A 做（或提前跟 lead 打招呼）；不抽函数的话，就按第 1 条留下手工复现记录，也算过。
3. 注意：这只是把判断变成可测，**不改变缓存策略**；改策略要先问 lead。

### P0-3　月历热力（丰容项，约 1 天）

需求：给 A 提供「某月每天专注分钟数」的只读数据，界面由 A 画。

- 建议 API：`MonthlyCalendar.Build(events, month, timeZone) → IReadOnlyList<DayCell>`（`DayCell(DateOnly Date, int FocusedMinutes, bool HasData)`）。
- 只用 events，不读 `daily_summary` 缓存（避免旧缓存污染月历）；已聚合过的日子可以对照校验。
- 性能：一次查一个月，别按天循环查库（SQLite 单连接，30 天 = 30 次查询会拖慢 UI 线程）。
- 隐私：返回的只有日期与分钟数，无类别、无标题。

### P0-4　诊断包（丰容项，约 1 天，**范围已拍板**）

**已拍板（ADR-0001 决策 2）**：两层结构，日志默认关。

| 层 | 内容 | 默认 |
| --- | --- | --- |
| 必含 | `settings.json`（`llm.apiKey` 置空）、`rules.json`、`yaya.db` 副本、环境信息（OS / .NET / exe 版本 / SHA-256） | ✅ 带 |
| 可选 | 最近 3 个 `yaya-*.log` | ❌ **默认不带**；用户勾选后弹一次确认「日志可能包含窗口标题片段」 |

- 只在用户点「导出诊断包」时生成，留在本地，不上传，不引入任何遥测。
- 数据库副本走 SQLite 备份 API，或先 `CloseAndFlush` 再拷；不能 `File.Copy` 正在写的库。
- **不许**因为"方便排查"把日志改成默认带——那等于把窗口标题交出去，与红线冲突。

### P1-1　三句话口径统一（**已拍板：不删，只标过时**，0.5 天）

**已拍板（ADR-0001 决策 1）**：`DailySummaryComposer` 加 `[Obsolete]`，注释写明旧口径与"勿新增调用"；**类不删、4 例测试不删**，`139` 口径保持不变。

- 已在代码里落地：`src/Yaya.Core/Services/DailySummaryComposer.cs` 加了 `[Obsolete]` 与注释；`tests/Yaya.Core.Tests/DailySummaryComposerTests.cs` 加 `#pragma warning disable CS0618`（写明原因），`dotnet build` 仍 0 warning。
- 你的活只剩**验证**：跑一次 `dotnet build` 看 0 warning、`dotnet test` 看 139。**不要**再改这个类的行为，也不要让它被生产代码调用。
- 若发现生产链路有人调用它 → 立即报告（这是 review 级错误）。

### P1-2　周报口径测试（**已拍板：缺日按 0**，0.5 天）

**已拍板（ADR-0001 决策 5）**：保持「缺日按 0」，不改从 events 重算分钟。**理由**：生产路径会逐日重算后再传入，`null` 基本只出现在"当天完全没事件"；从 events 重算等于在周报里造第二套聚合口径。

补 3 例：缺日为 `null` → 总量不含该日（在注释里写「缺日按 0 是设计，不是 bug」）；跨周事件被过滤；`Aborted` 不计入 `PomodorosCompleted`。

### P2

- 黄金时段展示（`PeakWindowStart/End` 已算好，缺文案与界面，A 为主）。
- 导出 CSV 增加 UTF-8 BOM（Excel 打开不乱码）——确认后再动，会改变文件字节。

---

## 4　契约（冻结面）

1. **`report_json` = `DailyReportData` 的序列化**，键名与顺序由 record 决定，不手写 JSON；`AggregationVersion` 当前 **2**，升版本必须同时给迁移判断与测试。
2. **schema**：`YayaDb.SchemaSql` 是三表唯一真源；加列/改列要同时改 `SaveDailyReport` / `TryGetDailyReport` / `GetAll*` 与 CSV 导出。
3. **时间口径**：入参 `DateOnly` + `TimeZoneInfo`，库内 UTC；**任何**"今天"的计算都走本地日界，不用 `DateTime.Today` 硬编码。
4. **出机白名单**：LLM 请求只发 1+7 字段；导出只发 7 个顶层键且 `apiKey` 为空；诊断包不含日志（除非用户勾选并确认）。
5. **三句话**：`IReportWriter.Write` 返回的文本必须恰好三句（数「。」），任何新写出器都要过这条。
6. **改契约流程**：群里发 diff + 影响面（DB/导出/LLM/UI 四处）→ lead 确认 → 同步 `ARCHITECTURE.md` §4/§5。

---

## 5　交付准则（DoD）

### 5.1 代码门禁

- [ ] `dotnet build` 0 warning 0 error
- [ ] `dotnet test` 全绿，C 包 54 例一条不少
- [ ] 改了聚合/写出器/DB 行为 → 必须有对应测试；纯 SQL 变更也要有 `YayaDbTests` 用例
- [ ] 没有把标题/进程名写进任何表、日志、导出、LLM 请求
- [ ] 时间计算没有绕过 `TimeZoneInfo`；没有 `DateTime.Today`
- [ ] 提交信息符合规范；分支 `feat/<短横线>`；已 rebase

### 5.2 验收（第 9 页原话）

| 原话 | 可执行标准 |
| --- | --- |
| 139 例全绿 | `dotnet test` → 139 通过（若因清理死代码降到 135，必须 lead 书面同意） |
| 旧缓存重算 1 次 | 按 §3 P0-2 的步骤复现一次，留下截图 + 日志行 |
| 导出脱敏核对 | 按 §3 P0-1 的清单逐项打勾，附一份真实导出文件（可先删事件明细） |

### 5.3 交付物

- 代码：PR + 变更说明（改了什么 / 为什么 / 怎么验）。
- 证据：`dotnet test` 输出；导出核对清单；重算前后 `daily_summary` 两行对照（`date / focused_minutes / report_json` 片段）。
- 打包：`任务C-2026-11-28-姓名.zip`，内含 `变更说明.md`、`test.log`、`导出内容说明.md`、截图。

### 5.4 日报（三行）

```
昨天：导出核对脚本 + 断言 3 条（PR #9）
今天：NeedsRecompute 抽函数 + 3 例测试
卡点：无（诊断包范围已拍板：必含 4 项、日志默认不带，见 ADR-0001 决策 2）
```

### 5.5 拒收标准

- 改 schema 却没改导出/CSV/读取路径
- 三句话变成两句或四句（含空数据分支）
- 导出里出现 `apiKey` 明文或标题字段
- LLM 请求体多出任何字段
- 用 `DateTime.Today` / 本地时间直接入库
- 删除测试来"让绿灯"（`139 → 135` 必须 lead 同意）
- 改 A/B/D 包的文件

---

## 6　红线

| 类别 | 红线 |
| --- | --- |
| 产品 | 复盘必须短（三句）；只给下一步，不评判、不打分、不做周排名；LLM 默认关闭 |
| 隐私 | 库中只有类别枚举；标题/进程名不进库、不进日志、不出机；导出剔除 `apiKey`；诊断包不含日志除非用户确认 |
| 数据 | 一键清空要真的清空（含日志文件，注意 Windows 句柄锁）；`settings.json` 保留属有意设计，需在说明页写清 |
| 工程 | 不加 ORM、不加迁移框架、不加云同步；单连接、单 UI 线程写库 |

---

## 7　接口与依赖

- **上游**：B 决定 `events.state` 的取值（`Focused/Distracted/Uncertain` + 番茄事件名）；D 保证每 2 秒最多写一行、写库只在状态迁移/纠正/番茄事件。
- **下游**：A 的复盘窗/记录窗/周报窗读你的产物；D 的日志不参与聚合。
- **冻结节奏**：`report_json` 与 schema 在 D+2 前确认；之后改动要同步 A（界面字段）和 D（日志对照）。
- **stub**：新增 Core 公共 API 先提 stub + 测试骨架；别让 A 的界面等你三天。

---

## 8　已知坑

1. **事件行是"前一段的结束时刻"**：把时间戳当"当前时刻"算，会把每段时长整体错位一格。
2. **`asOf` 只在当日传**：历史日传 `null`，否则会拿"现在"去截历史日，尾段永远算不满。
3. **`AggregationVersion` 默认 1**：新增字段不升版本，旧缓存会被当成"新口径"读，尾段数字会飘。
4. **`daily_summary` 是 upsert**：同一天多次生成会覆盖，`created_at_utc` 跟着变；测试断言别依赖时间。
5. **清空数据要处理日志句柄**：Windows 不允许删正在写的 `yaya-*.log`；仓库已改成 `Log.CloseAndFlush()` → 删 → 重建 logger，返回 bool 给 UI 提示（别再改回去）。
6. **`LlmSettings` 校验是安全边界**：`http://` 与 `localhost` 一律不启用，防止 API Key 明文走公网或打到本机代理。
7. **`OutputGuard` 是最后一道闸**：LLM 返回 121 个字也整体回退，别在 UI 层"截断一下就算了"。
8. **周报两条口径**：专注分钟来自日聚合，番茄数来自 events；缺日按 0 是设计，但要在测试里锁住，别让后来的人改成"从 events 重算分钟"。

---

## 9　给 AI agent 的启动提示词（可直接粘贴）

> 你在芽芽仓库 `D:\dev\yaya` 工作，负责 **C 包（复盘与数据）**。
>
> 先读：`ARCHITECTURE.md` §4–§5、`README.md` 红线、`芽芽_交接包C_复盘与数据.md`。
>
> 规则：
> 1. 只改 `src/Yaya.Core/Services/**`、`src/Yaya.Core/Storage/**`、`src/Yaya.Core.Tests/**`；`DataExporter.cs` 只在你负责的导出任务里动。
> 2. 任何行为变更必须先写测试；`dotnet test` 必须 139 全绿（不许靠删测试变绿）。
> 3. 三句话必须恰好三句（数「。」）；LLM 请求只能有 1+7 个字段；导出必须剔除 `apiKey`。
> 4. 不许把窗口标题/进程名写进库、日志、导出或 LLM 请求；时间一律走 `TimeZoneInfo` 本地日界。
> 5. 不改 A/B/D 包的文件；要改 schema 或 `report_json` 形状，停下来问我。
>
> 先跑 `dotnet test` 确认基线，然后按交接文档 §3 的 P0-1 → P0-2 → P0-3 顺序做，每完成一项贴 `git diff --stat` + 测试输出。

**陪 agent 干活的四条规矩**：

1. 一次一件事；要它贴 diff 与测试结果，不接受「已完成」。
2. 不许它自己 push / rebase / 改 `global.json` / 改测试项目引用。
3. 涉及数据口径的改动，让它先写「改动前后的数字对照」再动代码。
4. 它说「顺手删了没用的 `DailySummaryComposer`」就回退——那 4 例测试是 139 的一部分。

---

## 10　附录

**命令速查**

```bash
dotnet test
dotnet test --filter FullyQualifiedName~DailyReportAggregator
dotnet test --filter FullyQualifiedName~YayaDb
sqlite3 "%LOCALAPPDATA%\Yaya\yaya.db" ".schema"          # 有 sqlite3 时
```

**关键文件清单**

| 文件 | 作用 |
| --- | --- |
| `src/Yaya.Core/Services/DailyReportAggregator.cs` | 日聚合（尾段截断、最强窗、建议起点） |
| `src/Yaya.Core/Services/DailyReportData.cs` | `report_json` 的形状 + `CurrentVersion = 2` |
| `src/Yaya.Core/Services/RuleReportWriter.cs` | 在用三句话 |
| `src/Yaya.Core/Services/LlmReportWriter.cs` | 1+7 白名单、5s 超时 |
| `src/Yaya.Core/Services/OutputGuard.cs` | 120 字 + 9 禁词 |
| `src/Yaya.Core/Services/ReportWriterFactory.cs` | 规则/LLM 二选一 |
| `src/Yaya.Core/Services/WeeklyReportAggregator.cs` | 周报 |
| `src/Yaya.Core/Storage/YayaDb.cs` | schema + 全部 SQL |
| `src/Yaya.App/Services/DataExporter.cs` | JSON/CSV 导出 |
| `tests/Yaya.Core.Tests/DailyReportAggregatorTests.cs` | 14 例 |

**参考**

- 需求：SRS V0.2 FR-06 / FR-07 / FR-09；SRS V0.4 FR-10
- 设计：`ARCHITECTURE.md` §4 §5；`docs/design/SRS-V0.3修订对照与回填稿.md`
- 发布证据：`docs/release-drill-2026-10.md` §6.1（第 6 步复盘/周报实测）

# 芽芽 · 交接包 B｜判定内核（分类器与白名单 · 三态机与干预门控）

> 接手人：________（组员 B）　｜　交接日：2026-11-27　｜　仓库：`D:\dev\yaya` @ `9d438b2`
> 你领 **2 个块**：分类器与白名单、三态机与干预门控。
> 一句话：你负责「芽芽凭什么判断用户现在是在学还是在玩」——全产品的判断内核，也是最不能出错的一块。

---

## 0　十分钟上手

```bash
cd D:\dev\yaya
dotnet test                            # 期望：139 通过，0 失败
dotnet run --project src/Yaya.App      # 托盘 + 宠物窗，2 秒采一轮
git log --oneline -3                   # 9d438b2 / f35be90 / 3497d8c
```

前置：.NET 8 SDK（`global.json` 固定 8.0.x，`rollForward=latestFeature`）。三个项目：`Yaya.App`（WPF）/ `Yaya.Core`（纯逻辑）/ `Yaya.Core.Tests`。

**先读这四份**（按顺序，约 40 分钟）：
1. `README.md` —— 三大红线（不监控 / 不诊断 / 本地优先可清空）
2. `ARCHITECTURE.md` §2 采集边界、§3 三态状态机（R1–R7 完整决策表）
3. `docs/design/分类与白名单设计稿.md` —— 规则语义、优先级、上限
4. 本文件 §4 契约

---

## 1　你负责什么

| 块 | PPT 第 9 页原文 | 实际落点 | 现状 |
| --- | --- | --- | --- |
| 分类器与白名单 | `AppCategory`、`rules.json` | `src/Yaya.Core/Monitoring/`：`AppClassifier` `AppCatalog` `SiteCatalog` `CategoryRule` `BrowserTitleCleaner` `ClassificationResult`；`src/Yaya.App/Services/`：`RuleManager` `RulesStore` | ✅ 已实现，46 例绿 |
| 三态机与干预门控 | `StateMachine.cs`、`InterventionGate.cs` | `src/Yaya.Core/Monitoring/`：`FocusStateMachine` `FocusStateMachineOptions` `FocusTransition` `NudgeKind` `Observation` `FocusState`；门控另一半在 `App.xaml.cs → TryReserveNudgeDisplay` | ✅ 已实现，28 例绿 |

### 1.1 PPT 名称 ↔ 实际文件（别去找不存在的文件）

| PPT 写的 | 实际 | 说明 |
| --- | --- | --- |
| `Core/Classify/*` | `src/Yaya.Core/Monitoring/*` | 没有 `Classify` 目录 |
| `StateMachine.cs` | `FocusStateMachine.cs` | 类名 `FocusStateMachine`，sealed |
| `InterventionGate.cs` | **不存在** | 门控拆两处：Core 决定「这次该不该问」（`shouldNudge`），App 决定「现在能不能显示」（日上限 + 免打扰） |
| `rules.json` | `%LOCALAPPDATA%\Yaya\rules.json`，`RulesStore.CurrentVersion = 1` | 只存用户输入的字符串；不存标题、路径、URL |

### 1.2 不在你范围内（别改）

- 采样、P/Invoke、日志、打包、性能 → **D**
- 日聚合、三句话、SQLite schema、导出 → **C**
- 窗口、托盘、宠物动画、设置页交互 → **A（lead）**
- 你只改 `src/Yaya.Core/Monitoring/**` 与 `tests/Yaya.Core.Tests/**`；规则编辑器的**界面**归 A，你只提供后端能力。

---

## 2　现状（可直接验证，不用猜）

### 2.1 分类链路（顺序即优先级）

1. **用户进程规则**（`RuleTarget.Process`，`Exact`/`Contains`，大小写不敏感）→ `ClassificationSource.UserProcess`
2. **用户标题规则**（`RuleTarget.Title`，可加 `BrowserOnly`）→ `UserTitle`
3. **内置进程映射**（`AppCatalog`）→ `BuiltinProcess`
4. **浏览器站点兜底**（`SiteCatalog`，标题先过 `BrowserTitleCleaner`）→ `BuiltinSite`
5. **浏览器未知页** → `BrowserFallback`
6. 都不中 → `Unknown`（`ClassificationSource.Unknown`）

`RuleCategory.Ignore` → 映射为 `AppCategory.Unknown` 且 **静音**（`IsMuted=true`），既不算学习也不提醒。

**五个类别**（`AppCategory`）：`Study=0` / `Utility=1` / `Entertainment=2` / `Social=3` / `Unknown=4`。判定上 `Utility` 并入学习侧。

**结果类型**：

```csharp
public sealed record ClassificationResult(
    AppCategory Category, ClassificationSource Source,
    string? RuleId, string? MatchedSite, bool IsMuted, string Reason);
// Reason 面向用户，可能含规则值/进程名；**不写日志、不落库**（ARCHITECTURE §8）
```

### 2.2 三态机 R1–R7（先命中先生效）

| 规则 | 条件 | 结果 |
| --- | --- | --- |
| R1 | 微重启窗口内（默认 2 min） | `Uncertain`，**连类别切换都不记录** |
| R2 | 前台类别刚切换 < 宽限期（默认 8s） | `Uncertain`（防 Alt-Tab 路过误判） |
| R3 | `Study`/`Utility` 且空闲 < 阈值 | `Focused` |
| R4 | `Entertainment`/`Social` 且番茄钟非休息段 | `Distracted`（**新进入**才可能询问，同类 10 min 冷却） |
| R5 | `Study`/`Utility` 但空闲 ≥ 阈值（信号冲突） | `Uncertain` |
| R6 | 休息段 + 娱乐/社交（合法休息） | `Uncertain` |
| R7 | 其他（`Unknown` 等信号不足） | `Uncertain` |

**产品红线**：`Uncertain` 与微重启窗口内绝不发出任何打扰。

**公开 API（冻结）**：

```csharp
public sealed class FocusStateMachine
{
    public FocusState Current { get; }
    public bool InMicroRestart { get; }
    public event EventHandler<FocusTransition>? StateChanged;
    public FocusStateMachine(FocusStateMachineOptions? options = null, TimeProvider? clock = null);
    public FocusTransition Evaluate(in Observation sample);   // 纯逻辑：无 IO、无定时器、无 UI
    public CorrectionRecord MarkAsValid(string? note = null);  // 回退 Focused，结束微重启
    public CorrectionRecord MarkEscape(string? note = null);   // 进入微重启窗口，返回 Uncertain
}

public readonly record struct Observation(AppCategory Category, long IdleMilliseconds, PomodoroPhase Phase);
public sealed record FocusTransition(FocusState From, FocusState To, bool ShouldNudge, NudgeKind? NudgeKind);
public enum FocusState { Focused = 0, Distracted = 1, Uncertain = 2 }
public enum PomodoroPhase { None = 0, Focus = 1, Break = 2 }
public enum NudgeKind { ReturnToStudy = 0 }   // 冷却按 Kind 分键，为后续扩展预留
```

**阈值全部在 `FocusStateMachineOptions`**：`IdleThresholdMilliseconds` / `CategorySwitchGraceMilliseconds` / `NudgeCooldownMinutes` / `MicroRestartMinutes`。方法体里不写数字。

### 2.3 干预门控（两段式，这是最容易误解的地方）

```
FocusStateMachine.Evaluate → FocusTransition.ShouldNudge     （Core：新进入 Distracted + 同类冷却）
        ↓ MonitoringLoop.NudgeRequested 事件
App.xaml.cs → TryReserveNudgeDisplay()                        （App：免打扰时段 → 跨日重置 → 日上限 clamp(1,10) → 计数+1 并落 settings）
        ↓
PetViewModel 气泡（≤20 字，10 秒自动消失 —— A 包）
```

- 免打扰默认 `23:00–07:00`，支持跨零点；配置损坏时**按不免打扰处理**（绝不因设置问题吞掉提醒）。
- 日上限默认 3，可配 1–10；实测「6 次触发拦截到 3 次」。
- 关闭提醒（`NudgeEnabled=false`）立即生效，不需要重启。

### 2.4 当前证据

- `dotnet test` **139/139 全绿**（2026-11-27 复跑，`9d438b2`）。
- B 包相关 **85 例**：`FocusStateMachineTests` 28、`AppClassifierTests` 18、`AppCatalogTests` 14、`SiteCatalogTests` 12、`BrowserTitleCleanerTests` 13。
- 第 9 页说的「判定相关 46 例」= 状态机 28 + 分类器 18，这两个才是判定核心；其余 39 例是数据源（目录/站点/清洗）。
- 实测日志样本：`Uncertain->Distracted (Entertainment/msedge, idle 6047ms)`、`Uncertain->Focused (Study/Code, idle 16ms)`。

---

## 3　还缺什么（按此顺序做，P0 没做完不要碰 P1）

### P0-1　宽限期参数化（丰容项「宽限期参数」，约 0.5 天）

现状：`CategorySwitchGraceMilliseconds` 已在 `Options` 里，但设置页改不了，代码里只有默认值。

做法（**别重建状态机**，重建会丢 `_lastCategory` 和冷却状态）：

1. `FocusStateMachineOptions` 增加校验（3 000–30 000 ms）与 `TODO(校准)` 注释。
2. `FocusStateMachine` 增加 `public void ApplyOptions(FocusStateMachineOptions options)`：只替换字段，**不重置** `_lastCategory` / `_categoryChangedAt` / `_lastNudgeAt` / `_microRestartUntil`。
3. App 侧：`AppSettings` 加字段并持久化；设置页滑杆/输入（3–30s，默认 8s）由 A 提供界面，你提供 VM 属性与 `ApplyOptions` 调用点。
4. 单测 3 例：改动后立即生效；宽限期内仍 `Uncertain`；冷却不因改参数被清空。

**验收**：手动把宽限期改成 30s，Alt-Tab 来回切 5 次，日志里不出现 `Focused`；改回 8s 恢复。

### P0-2　规则文件迁移用例 10 条（第 9 页验收硬指标，约 0.5 天）

现状：`RulesStore`（App 层）负责读写，`AppRules.Sanitize`（Core）负责清洗，但没有迁移测试。

阻塞点：`RulesStore` 在 App 层，测试项目只引 `Yaya.Core`。建议把「JSON DTO ↔ `CategoryRule`」的编解码下沉为 `src/Yaya.Core/Monitoring/RulesFileCodec.cs`（纯函数、无 IO），`RulesStore` 只保留文件路径与异常处理，然后测 Codec。

10 条用例（参数化，放 `tests/Yaya.Core.Tests/RulesFileCodecTests.cs`）：

1. 缺 `rules` 字段 → 空列表，不抛
2. 未知枚举值（如 `"category": "Study2"`）→ 该条丢弃，其余保留
3. `value` 超长（129 字符）→ 丢弃该条
4. `value` 全空白 → 丢弃该条
5. 重复 `Id` → 保留原样（不合并、不覆盖）
6. `version: 2`（高于当前 1）→ 整份忽略，记 WRN，不覆盖原文件
7. JSON 损坏 → 返回空列表，坏文件改名留证
8. 大小写/空白（`" Chrome "` 与 `"chrome"`）→ 归一化后同一条术语义
9. `BrowserOnly=true` 用在 `Process` 规则 → `Normalize()` 清成 `false`
10. 101 条 → 截断为 100 条，顺序不变

**验收**：`dotnet test --filter FullyQualifiedName~RulesFileCodec` 10 条全绿；手工把 `rules.json` 改成坏 JSON，启动不崩、日志有 WRN。

### P0-3　分类原因一句话（丰容项，约 0.5 天）

`Reason` 已经存在，缺的是**稳定文案**与**隐私测试**。

1. 定 5 类来源句式（中文 ≤20 字，不出现标题原文）：
   - `UserProcess` → 「你把它标成了学习」
   - `UserTitle` → 「按你加的标题规则判断」
   - `BuiltinProcess` → 「按内置应用清单判断」
   - `BuiltinSite` → 「按站点清单判断」
   - `Unknown` → 「认不出这个窗口，先不算」
2. 加单测：`Reason` 不含窗口标题原文（构造一个 `windowTitle = "【考研数学】第三章"` 的样本，断言 `Reason` 里不出现该串）。
3. 展示位由 A 放在「状态说明」页，你只交 `Reason` 与 `ClassificationSource`。

### P1（有余力再做，先报 lead）

- **规则编辑器后端收口**：`RuleManager` 已有 `Upsert` / `AddProcessRule` / `ResetToDefault`；补「同进程被两条规则命中取第一条」的显式测试、100 条上限提示、删除后即时生效（`MonitoringLoop.UpdateClassifier` 已有）。
- **判定可解释数据**：给 UI 提供最近 5 次判定的内存环形缓冲（不落库、不进日志），与 A 对界面。
- **迁移扩展**：旧 `settings.json` 缺字段（`NudgeDailyLimit` / `QuietStart` 缺失）时的默认值兜底测试。

### P2（不做也行）

- `Ignore` 规则是否要影响 `events` 表的写入（当前只影响分类与提醒）——**已拍板（ADR-0001 决策 4）：忽略 = 完全当不存在**。不写 `events` 行、不计入专注/游离/纠正任何口径、复盘里表现为"未分类空白"；取消忽略不追溯历史。你要做的是把这条语义写进 `AppClassifier` / `CategoryRule` 的注释，并在规则编辑器的提示文案里跟 A 对齐一句「忽略的应用不计入统计」。**不要**改成"忽略但仍计时"。

---

## 4　契约（冻结面，动之前先在群里发 diff）

1. **入参出参固定**：`Evaluate(in Observation)` / `MarkAsValid` / `MarkEscape` / `FocusTransition(FocusState From, FocusState To, bool ShouldNudge, NudgeKind? NudgeKind)`。加参数 = 全组返工。
2. **阈值不进方法体**：所有数字走 `FocusStateMachineOptions`；新增阈值必须给默认值 + `TODO(校准)` + 写进 ARCHITECTURE §3。
3. **隐私**：Core 不认识进程名/标题；`AppClassifier.Classify(string? processName, string? windowTitle)` 是唯一入口；`Reason` 不写日志、不落库、不进 LLM。
4. **语义**：`Uncertain` 永不问；只有「新进入 `Distracted`」才可能 `ShouldNudge=true`；冷却按 `NudgeKind` 分键。
5. **`rules.json`**：数组顺序 = 优先级；最多 100 条；`Ignore → Unknown` 且静音；只存用户输入字符串；版本号当前 1。
6. **改契约流程**：群里发 diff + 受影响调用点 → lead 确认 → **同一天**补测试与 ARCHITECTURE 同步。

---

## 5　交付准则（DoD）

### 5.1 代码门禁（缺一条就不算完）

- [ ] `dotnet build` **0 warning 0 error**
- [ ] `dotnet test` **全绿**，且 B 包 85 例一条不少
- [ ] 新增/改动的 Core 行为**都有测试**（`CONVENTIONS.md` §4）；无法单测的（UI/托盘）不许放进 Core
- [ ] 阈值没有硬编码；新增阈值有默认值 + 注释
- [ ] 没改别人包的文件；跨包改动有群里记录
- [ ] 提交信息符合 `<type>(<scope>): 中文祈使句 ≤50 字`；一个提交一件事
- [ ] 分支 `feat/<短横线>`，已 rebase 到 `main`，历史线性

### 5.2 验收（第 9 页原话 + 可执行标准）

| 原话 | 可执行标准 |
| --- | --- |
| 判定相关 46 例全绿 | `dotnet test --filter "FullyQualifiedName~FocusStateMachine|FullyQualifiedName~AppClassifier"` → 46 通过 |
| 10 条迁移用例 | `dotnet test --filter FullyQualifiedName~RulesFileCodec` → 10 通过，且覆盖 §3 P0-2 的十种输入 |

### 5.3 交付物

- **代码**：PR（或 `git diff` 补丁）+ 变更说明（改了什么 / 为什么 / 怎么验，各一句）。
- **证据**：`dotnet test` 输出摘要（截图或 `test.log`）；改了阈值或规则的，附**前后对比**（例：宽限期 8s → 5s，Alt-Tab 误判次数变化）。
- **打包命名**：`任务B-2026-11-28-姓名.zip`，内含 `变更说明.md`、`test.log`、截图（如有）。

### 5.4 日报（每天 10 分钟，直接发群里）

```
昨天：宽限期 ApplyOptions + 3 例测试（PR #12）
今天：RulesFileCodec 下沉 + 前 5 条迁移用例
卡点：RulesStore 的 File IO 要不要一起下沉？我自己判断为不用，如不同意请说。
```

卡住超过 30 分钟就写进「卡点」，不要自己猜着改。

### 5.5 拒收标准

- 没有测试的 Core 行为变更
- 阈值硬编码在方法体
- `Reason` 里出现窗口标题原文
- `Uncertain` 状态下触发提醒
- 破坏 `rules.json` 向后兼容（版本号不变却改了字段语义）
- 改了 A/C/D 包的文件
- 提交信息是 `update` / `fix bug` / `misc`

---

## 6　红线

| 类别 | 红线 |
| --- | --- |
| 产品 | 不诊断、不评判、不排名、不对比；提醒 ≤20 字、每日 ≤3、23:00–07:00 静默、可永久关闭 |
| 隐私 | 不采集屏幕内容/键盘内容/摄像头/麦克风；标题只在内存；不写日志、不落库、不出机 |
| 工程 | 不加 ORM、DI 框架、消息队列、后台服务；不引入多线程写库；不绕过 `App` 门面 |
| 边界 | 只改自己包；跨包先发消息 |

---

## 7　接口与依赖

- **上游（谁喂你数据）**：D 的 `MonitoringLoop` 每 2 秒：读前台窗口 → `AppClassifier.Classify` → 组 `Observation` → `FocusStateMachine.Evaluate`。你只消费 `Observation`，不碰 P/Invoke。
- **下游（谁用你的输出）**：A 的界面（姿态、气泡、状态说明）、C 的落库（`events.state`）、D 的日志（`ClassificationChanged` 事件的结构化字段）。
- **冻结节奏**：D+2 结束前确认契约；之后每次改动同步 A/C/D。
- **stub 约定**：需要新增 Core 公共类型时，先提 **stub + 空实现 + 测试骨架**，保证别人能编译；不要一次性大改。
- **每日集成**：18:00 前 `main` 可编译、全绿；红灯不进主分支。

---

## 8　已知坑（都是踩过的，别重踩）

1. **首个样本不算「刚切换」**：代码把 `_categoryChangedAt` 前拨一个宽限期，否则冷启动前 8 秒全是 `Uncertain`。改这段前先读注释。
2. **微重启窗口内不更新 `_lastCategory`**：窗口结束后要重新建立基线；在窗口内更新会导致窗口一结束就误判。
3. **冷却按 `NudgeKind` 分键**：新增询问类型必须新增 key，否则两类询问互相压制。
4. **`BrowserOnly` 只对标题规则有意义**：进程规则带 `BrowserOnly` 会被 `Normalize()` 清掉（有测试）。
5. **标题兜底必须过 `BrowserTitleCleaner`**：直接拿原始标题匹配，会把任何含「bilibili」字样的窗口都判成娱乐。
6. **上限是静默丢弃 + WRN，不是抛异常**：`rules.json` 里 129 字符的值、未定义枚举、超 100 条都走丢弃路径；改成抛异常会拖垮启动。
7. **`Reason` 不进日志**：`ClassificationResult` 文档注释写死了这条；`ARCHITECTURE.md` §8 有结构化字段清单。
8. **别在 `Evaluate` 里读时钟之外的东西**：`TimeProvider` 注入是为了测试；`DateTimeOffset.Now` 直接调用会让 28 例里的时间相关用例变脆。

---

## 9　给 AI agent 的启动提示词（可直接粘贴）

> 你在芽芽仓库 `D:\dev\yaya` 工作，负责 **B 包（判定内核）**。
>
> 先读：`README.md`、`ARCHITECTURE.md` §2–§3、`docs/design/分类与白名单设计稿.md`、`芽芽_交接包B_判定内核.md`。
>
> 规则：
> 1. 只改 `src/Yaya.Core/Monitoring/**` 和 `tests/Yaya.Core.Tests/**`。
> 2. 任何 Core 行为变更必须先写测试，`dotnet test` 必须 139+ 全绿。
> 3. 阈值只能进 `FocusStateMachineOptions`，方法体里不写数字。
> 4. `Reason` 里不许出现窗口标题原文；不许 `new SqliteConnection`；不许改 App 层契约。
> 5. 不改 A/C/D 包的文件；需要改公共签名时停下来问我。
>
> 开工前先跑 `dotnet test` 确认基线，然后按交接文档 §3 的 P0-1 → P0-2 → P0-3 顺序做。每完成一项，贴 `git diff --stat` + 测试输出摘要，等我确认再继续。

**陪 agent 干活的四条规矩**（给人看）：

1. 一次只让它做一件事；做完要 `git diff --stat` + 测试结果，不要「已完成」三个字。
2. 不许它自己 `push` / `rebase` / 改 CI / 改 `global.json`。
3. 让它先写测试再改实现（红→绿）；B 包是纯逻辑，最适合 TDD。
4. 它说「顺手重构了一下」就回退——`CONVENTIONS.md` §4 不允许顺手。

---

## 10　附录

**命令速查**

```bash
dotnet test                                                        # 全部
dotnet test --filter FullyQualifiedName~FocusStateMachine          # 28 例
dotnet test --filter FullyQualifiedName~AppClassifier              # 18 例
dotnet test --filter "FullyQualifiedName~FocusStateMachine|FullyQualifiedName~AppClassifier"  # 46 例
dotnet run --project src/Yaya.App
```

**关键文件清单**

| 文件 | 作用 |
| --- | --- |
| `src/Yaya.Core/Monitoring/FocusStateMachine.cs` | R1–R7 决策表 + 询问门控（Core 侧） |
| `src/Yaya.Core/Monitoring/FocusStateMachineOptions.cs` | 四个阈值 |
| `src/Yaya.Core/Monitoring/AppClassifier.cs` | 分类入口 |
| `src/Yaya.Core/Monitoring/AppCatalog.cs` | 内置进程映射 |
| `src/Yaya.Core/Monitoring/SiteCatalog.cs` | 浏览器站点兜底 |
| `src/Yaya.Core/Monitoring/BrowserTitleCleaner.cs` | 标题清洗 |
| `src/Yaya.Core/Monitoring/CategoryRule.cs` | 规则模型 + `AppRules.Sanitize` + 归一化 |
| `src/Yaya.Core/Monitoring/ClassificationResult.cs` | 分类结果与来源枚举 |
| `src/Yaya.App/Services/RuleManager.cs` | 规则增删改（App 侧） |
| `src/Yaya.App/Services/RulesStore.cs` | `rules.json` 读写与版本检查 |
| `src/Yaya.App/App.xaml.cs`（`TryReserveNudgeDisplay`，约 829 行） | 日上限 + 免打扰（App 侧门控） |
| `tests/Yaya.Core.Tests/FocusStateMachineTests.cs` | 28 例 |

**参考**

- 需求：SRS V0.2 的 FR-02（本地采集）、FR-03（三态推断）、FR-04（轻问）、FR-05（纠正降频）、FR-11（自定义规则，V0.4）
- 设计：`ARCHITECTURE.md` §2 采集边界、§3 状态机；`docs/design/分类与白名单设计稿.md`
- 近期相关提交：`3497d8c` / `bb5c883` / `3fc9655`（设置页只读属性绑定崩溃——**教训：只读属性别做双向绑定**）

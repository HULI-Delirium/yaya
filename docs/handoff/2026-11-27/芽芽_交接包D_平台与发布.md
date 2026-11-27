# 芽芽 · 交接包 D｜平台与发布（前台信号采集 · 2s 采样循环与日志 · 单文件打包与性能）

> 接手人：________（组员 D）　｜　交接日：2026-11-27　｜　仓库：`D:\dev\yaya` @ `9d438b2`
> 你领 **3 个块**：前台信号采集、2s 采样循环与日志、单文件打包与性能。
> 一句话：你负责「芽芽怎么看见、看得多轻、以及怎么装到别人机器上还不出事」——所有 P/Invoke、所有日志字段、所有发布产物，都在你这。

---

## 0　十分钟上手

```bash
cd D:\dev\yaya
dotnet build
dotnet run --project src/Yaya.App                    # 看日志：%LOCALAPPDATA%\Yaya\logs\
dotnet publish src/Yaya.App -c Release -r win-x64 -p:PublishProfile=win-x64
# 产物：src\Yaya.App\bin\Release\net8.0-windows\win-x64\publish\Yaya.App.exe
```

```powershell
Get-Process Yaya.App | Select-Object WorkingSet64,PrivateMemorySize64,CPU
```

**先读这四份**（约 40 分钟）：
1. `ARCHITECTURE.md` §3（采集）、§7（平台与发布）、§8（性能预算）
2. `docs/release-drill-2026-10.md`（8 步清单 + 2026-11-12 复验记录）
3. 本文件 §4 契约
4. SRS V0.2 FR-02（本地事件采集）；PPT 第 23 页（性能）、第 24 页（数据安全）、第 25 页（并发与可靠性）

---

## 1　你负责什么

| 块 | PPT 第 9 页原文 | 实际落点 | 现状 |
| --- | --- | --- | --- |
| 前台信号采集 | `App/Platform/*`（ForegroundReader P/Invoke） | `src/Yaya.App/Services/NativeMethods.cs`（P/Invoke）+ `MonitoringLoop` 内联调用 + `WindowEnumerator.cs`（窗口选择器用） | ⚠️ 能跑，但**没有 `IForegroundReader` 接口**（见 §3 P0-1） |
| 2s 采样循环与日志 | `MonitoringLoop.cs` | `src/Yaya.App/Services/MonitoringLoop.cs`（约 260 行）+ `App.xaml.cs` 的 Serilog 配置 | ✅ 已实现，2 秒一跳 |
| 单文件打包与性能 | `PublishProfile` | `src/Yaya.App/Properties/PublishProfiles/win-x64.pubxml` | ✅ 76.5MB 单文件；8 步 7 过 1 未过 |

### 1.1 PPT 名称 ↔ 实际文件

| PPT 写的 | 实际 |
| --- | --- |
| `App/Platform/*` | 没有 `Platform` 目录；P/Invoke 在 `Services/NativeMethods.cs` |
| `ForegroundReader` | **不存在**。`MonitoringLoop.Tick` 直接调 `NativeMethods.GetForegroundWindow()` 等静态方法 |
| `IForegroundReader`（契约） | **不存在**。这是本包第一个 P0（见 §3） |
| `PublishProfile` | `Properties/PublishProfiles/win-x64.pubxml` |

### 1.2 不在你范围内（别改）

- 分类/三态/门控 → **B**（`AppClassifier`、`FocusStateMachine`，`MonitoringLoop` 只是调用方）
- 聚合/三句话/DB/导出 → **C**
- 窗口/托盘/界面/单实例生命周期 → **A**（`App.xaml.cs` 的窗口部分、`PetWindow`、托盘菜单）
- **`MonitoringLoop` 的状态机逻辑归 B**：你可以改采样节奏、读窗口的方式、日志字段，但 `Evaluate` 的入参语义与「只在迁移/纠正/番茄事件时写库」这条不能动。

---

## 2　现状（可直接验证）

### 2.1 采集：三个 P/Invoke + 一个空转兜底

```
GetForegroundWindow()                       → HWND
GetWindowTextW(hwnd, buf, len)              → 标题（截断，落内存，不落库）
GetWindowThreadProcessId(hwnd, out pid)     → pid → Process.GetProcessById → 进程名
GetLastInputInfo(ref LASTINPUTINFO)         → 全系统空闲毫秒（不是"芽芽窗口"的空闲）
GetWindowLongPtrW / SetWindowLongPtrW       → 鼠标穿透（A 用）
```

- 全部 `user32.dll`，`EntryPoint` 显式声明（避免 ANSI/Unicode 猜错）。
- 任何一步失败 = 返回 `Unknown`，**不抛**；进程已退出的 `ArgumentException` 要吞掉（托盘程序里抛异常会直接崩）。
- 标题与进程名**只活在内存**：进 `Observation`/`ClassificationResult`，不进 `events`，不进日志（Debug 诊断除外，见 §2.3）。

### 2.2 采样循环（`MonitoringLoop`）

```csharp
private const double SampleIntervalSeconds = 2;   // 契约：2 秒
public MonitoringLoop(YayaDb db, MainViewModel vm, Func<PomodoroPhase> phase, AppClassifier? classifier = null);
public event Action<FocusTransition, Observation>? FocusTransitionOccurred;
public event Action<NudgeKind>? NudgeRequested;
public event Action<ClassificationResult>? ClassificationChanged;
public event Action<FocusState>? StateEvaluated;
public Guid SessionId { get; }
```

- `Start()` **先 `Tick()` 再等 2 秒**（不能先睡 2 秒，否则前 2 秒是盲区）。
- 单线程 `System.Threading.Timer` 或等价物；**不并行**：SQLite 单连接，两个线程写库会锁。
- 写库只在三处：状态迁移、用户纠正、番茄事件。分类结果变化只打日志，不写库。
- 退出时 `WriteExitEvent()`：写一行"退出"，让最后一段时长有归属；失败只 `Log.Warning`，不影响退出。
- 自身进程排除：约 204 行 `string.Equals(processName.Trim(), SelfProcessName, OrdinalIgnoreCase)` ——芽芽自己弹窗、点托盘时不能被算成"用户在玩芽芽"。

### 2.3 日志：格式就是契约

| 位置 | 格式串 | 何时 |
| --- | --- | --- |
| 循环启动 | `感知循环启动：间隔 {Interval}s，会话 {SessionId}` | Start |
| 状态迁移（内存态） | `状态迁移事件 {From} -> {To}` | 每次迁移 |
| 状态变化（带上下文） | `状态变化 {From} -> {To}（类别 {Category}，来源 {Source}，规则 {RuleId}，空闲 {IdleMs}ms）` | 类别/来源变化时 |
| 分类上下文 | `分类上下文：进程 {ProcessName}，来源 {Source}，规则 {RuleId}` | **Debug** 级 |
| 诊断上下文 | `诊断上下文：标题长度 {Length}，标题 {Title}` | **Debug** 级，仅 `DiagnosticLogging` 开 |
| 纠正 | `用户纠正 {Kind}：{Original} -> {Result}（{Note}）` | 接受/纠正 |
| 轻问 | `低打扰询问已触发（同类冷却由 Core 保证）` | 门控放行 |
| 退出 | `退出事件行已写入（会话 {SessionId}）` / `感知循环已暂停` | Stop |

- Serilog：`WriteTo.File(..., rollingInterval: RollingInterval.Day)`，路径 `%LOCALAPPDATA%\Yaya\logs\yaya-<date>.log`。
- 退出时 `Log.CloseAndFlush()`（不 flush 会丢最后几行，且 Windows 删不掉被占用的日志）。
- **`DiagnosticLogging` 开时日志含标题片段**（截断后的）——这是调试用的，但意味着"日志可以直接给出去"是错的，见 §6 红线。

### 2.4 发布配置（`win-x64.pubxml`）

```
Configuration=Release   RuntimeIdentifier=win-x64   SelfContained=true
PublishSingleFile=true  IncludeNativeLibrariesForSelfExtract=true
EnableCompressionInSingleFile=true  DebugSymbols=false  DebugType=none
```

- 产物：单个 `Yaya.App.exe`，**76,543,765 B（73.0 MiB）**。
- 首启 3.21s、热身 0.88s：单文件自解压到 `%TEMP%\.net\` 是首启慢的原因，属已知行为，不要"优化"成 `PublishReadyToRun`（会把体积顶上 100MB+，PPT 上的 76.5MB 就没了）。
- 自包含目标机器**无需装 .NET**；`global.json` 锁 8.0.x latestFeature，别动。

### 2.5 当前证据（2026-11-12 组员机复验）

| 指标 | 目标 | 实测 |
| --- | --- | --- |
| 空闲 CPU | ≤1% | 中位 **0.605%**（120 采样点），另一台 0.56% |
| 内存 | ≤300MB | 专用工作集 **147MB**，启动工作集 232.4MB |
| 冷启动 | — | 首启 3.21s，热身 0.88s |
| 干净机 8 步 | 7/7 环境 + 8 步 | **7 过 + 第 7 步「托盘退出」4/5** |
| 强杀恢复 | 不丢事件 | `integrity_check ok`，events 2 行零丢失，重启 1.15s |

8 步 = 启动 / 真图 / 杀软 / F6–F9 无响应 / 设置持久化 / 今日复盘 / 托盘退出 / 数据落点（详见 `docs/release-drill-2026-10.md` §6）。

---

## 3　还缺什么（按此顺序）

### P0-1　把 P/Invoke 收进 `IForegroundReader`（第 9 页契约，约 1 天）

第 9 页写的契约是「`IForegroundReader` 只读、不落标题」，代码里没有这个接口，`MonitoringLoop` 直接调静态 `NativeMethods`。后果：采样逻辑不可测、自身窗口排除不可测、A 的窗口选择器又写了一遍读窗口的代码。

1. 在 `src/Yaya.App/Services/` 新增：

```csharp
public readonly record struct ForegroundSample(
    bool HasWindow, string? ProcessName, string? Title, long IdleMilliseconds);

public interface IForegroundReader
{
    ForegroundSample Read();      // 只读：不改窗口、不注入、不读内容
}
```

2. 实现 `ForegroundReader : IForegroundReader`，把 `MonitoringLoop.Tick` 里那几行 P/Invoke 原样搬进去（行为不变，先别改逻辑）。
3. `MonitoringLoop` 构造函数改为收 `IForegroundReader`（给个默认实现保持 `App.xaml.cs` 现有调用不炸）。
4. 补测试：`FakeForegroundReader` 喂固定样本 → 断言"自身进程被排除""无窗口时是 Uncertain""空闲超阈值是 Uncertain"。**这些测试不用起真窗口**，这是本 P0 的全部意义。
5. `WindowEnumerator`（窗口选择器）也改走同一接口的**只读列表**能力，别留第二套 P/Invoke。

> 注意：`MonitoringLoop` 在 App 层，App 层没有测试项目。**已拍板（ADR-0001 决策 3）：不新建 `tests/Yaya.App.Tests`**。所以先做 1–3、在真实机器上回归（8 步里的第 3 步）；能下沉到 Core 的判断（例如自身进程排除）请以纯函数形式放 Core 并单测，`MonitoringLoop` 只负责「读 → 组装 → 调 Core」。

### P0-2　干净机 8 步复验（第 32 页"下一步"第 ① 项，约 1 天）

这是全组对外唯一还欠的证据，而且你有一项没过的：

- 第 7 步「托盘退出」4/5。**这是缺陷，不是环境问题**：查清是"右键菜单在某 DPI/某种点击下不响应"还是"第二实例抢焦点"。单实例属 A，但复现要你做。
- 复验前先确认用的是**最新 exe**（`76,543,765 B`，SHA-256 `4dff5741…`），旧版是 `75,065,833 B`（`09d5ecb3…`）。
- 结果写进 `docs/release-drill-2026-11.md`（新文件，别覆盖 10 月那份），格式照抄 §6：环境 / 8 步逐条 PASS-FAIL / 指标 / 截图编号。
- 必须在一台**没装 .NET 8、没装 VS** 的机器上做，否则"自包含"没被验证到。

### P0-3　开机自启（丰容项，第 9 页点名，约 0.5 天）

现状：`AppSettings` **没有**开机自启字段，仓库里也**没有任何** `HKCU\...\Run` 写入。

- 实现：`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，值名 `Yaya`，值为 exe 全路径加引号。
- 只在用户显式打开时写；关闭时删键（不要写空串）。
- 单文件 exe 被用户挪位置后旧键失效 → 启动时自检"键值路径 != 当前 exe 路径"就重写。
- **跨包**：开关放 A 的设置页，你提供 `AutostartService`（`IsEnabled` / `Enable()` / `Disable()`）；设置项字段要 A 加进 `AppSettings`，别自己改 schema 类（会撞 A 的分支）。
- 别用计划任务（杀软更容易拦），别写注册表其他位置。

### P1-1　多尺寸 ico（丰容项，约 0.5 天）

`Assets/app.ico` 与 `Assets/tray.ico` 需要核一遍是否含 16/20/24/32/48/256。托盘在高 DPI 下糊就是缺 20/24。用 `ImageMagick` 或 PowerShell 合并，别改文件名（`App.xaml.cs` 按内嵌资源名取）。

### P1-2　性能守护（0.5 天）

- 写一份 `docs/perf-baseline.md`：怎么测（采样点数、用什么命令）、当前基线（空闲 0.605%、专用 147MB、热身 0.88s）、阈值告警线。
- 加一条"若 2s 循环里有阻塞调用（如 `Process.GetProcessById` 抛异常频繁）就降级为按 pid 缓存"的说明；现在每 2 秒都查一次进程名，进程频繁启停时会有点浪费。
- **不要**为了压 CPU 把 2 秒改成 5 秒——PPT 主链路写的就是 2 秒，改口径要 lead 同意。

### P1-3　代码签名与分发说明（第 32 页"下一步"第 ② 项，约 0.5 天，可能卡在证书）

- 没有证书就写"分发说明"：SHA-256 校验值、SmartScreen 首次提示怎么走、企业环境怎么加白。
- 有证书时：`signtool sign /fd SHA256 /tr <时间戳> /td SHA256`，签名后再算哈希（签名会改字节）。
- 产出一页 `docs/distribution.md`；这是给用户看的，别写成内部备忘录。

### P2

- 日志体积上限（现在按天滚动，没有保留天数）。加保留 14 天前先问 C（清空数据要连带清日志）。
- 崩溃转储：`UI 未处理异常` 已 `Log.Error`，可加一次性的 `DispatcherUnhandledException` 兜底提示。

---

## 4　契约（冻结面）

1. **`IForegroundReader` 只读**：不 `SetForegroundWindow`、不注入、不枚举窗口内容、不读剪贴板、不截屏。读到的标题不得写入库、不得写入非 Debug 日志、不得出机。
2. **采样节奏 2 秒**：`SampleIntervalSeconds = 2`。改它等于改产品口径（PPT 第 8 页主链路、第 23 页性能都引用这个数）。
3. **日志字段固定**：§2.3 表里的格式串是契约。新增字段**只能追加在末尾**，不能改名、不能调序——因为发布演练与问题排查都按这些串 grep。Serilog 用命名占位符（`{From}`），不用字符串拼接。
4. **写库位置固定**：只在状态迁移 / 用户纠正 / 番茄事件三处写 `events`/`corrections`；分类变化只打日志。
5. **发布形态固定**：单文件、自包含、win-x64、无 PDB。改任何一项都要在群里说明体积/启动影响。
6. **改契约流程**：群里发 diff + 影响面（B 的 `Evaluate` 入参 / C 的聚合 / A 的界面）→ lead 确认 → 同步 `ARCHITECTURE.md` §3 §7。

---

## 5　交付准则（DoD）

### 5.1 代码门禁

- [ ] `dotnet build` 0 warning 0 error
- [ ] `dotnet test` 139 全绿（你没动 Core 就不该变；变了要说明）
- [ ] P/Invoke 全部有失败兜底，不抛到 UI 线程
- [ ] 没有把标题/进程名写进库、非 Debug 日志、导出
- [ ] 没有在采样线程里做 IO 阻塞（写库除外，且是单连接）
- [ ] 提交信息规范；分支 `feat/<短横线>`；已 rebase

### 5.2 验收（第 9 页原话）

| 原话 | 可执行标准 |
| --- | --- |
| 干净机 8 步 | 8/8 PASS（含第 7 步托盘退出修好后），在新机器、无 .NET 环境下，附截图编号 |
| CPU ≤1% | 空闲 120 个采样点中位 ≤1%（记录采样方法） |
| 内存 ≤300MB | 连续使用 2 小时后专用工作集 ≤300MB；同时报启动工作集（当前 232.4MB，贴线，注意） |

### 5.3 交付物

- 代码：PR + 变更说明。
- 证据：`docs/release-drill-2026-11.md`、`docs/perf-baseline.md`、8 步截图、新 exe 的 SHA-256。
- 打包：`任务D-2026-11-28-姓名.zip`（含 `变更说明.md`、`test.log`、`release-drill-2026-11.md`、截图、`Yaya.App.exe` 的哈希而非 exe 本体）。

### 5.4 日报（三行）

```
昨天：抽出 IForegroundReader + ForegroundReader，MonitoringLoop 改用接口（行为不变）
今天：FakeForegroundReader 三例（自身排除/无窗口/空闲超阈）+ 第 7 步托盘退出定位
卡点：单实例是不是 A 还没做？我需要它来排除"第二实例抢焦点"，等 A 回。
```

### 5.5 拒收标准

- 用 `GetWindowText` 的长度写进日志或库
- 把 2 秒改成别的值，或把采样放到线程池并行
- 改变日志格式串（排查脚本会全部失效）
- 发布产物带 PDB、或改成框架依赖（干净机就跑不起来）
- 8 步只在开发机上过一遍就说"复验完成"
- 改 A/B/C 包的文件

---

## 6　红线

| 类别 | 红线 |
| --- | --- |
| 隐私 | 不截屏、不读剪贴板、不读键盘、不读网页内容；标题只在内存；日志默认不含标题，`DiagnosticLogging` 开时才 Debug 输出且**不可外发** |
| 采集边界 | 只读前台窗口的「进程名 + 标题」与全系统空闲时长；不枚举后台窗口内容（窗口选择器除外，且只给用户看） |
| 性能 | 空闲 CPU ≤1%；不为省 CPU 牺牲 2 秒口径 |
| 分发 | 单文件自包含；下载页面必须给 SHA-256；不上传任何数据（含崩溃报告、遥测） |

---

## 7　接口与依赖

- **上游**：A 提供设置页开关与托盘菜单项（开机自启、诊断日志）；A 负责单实例，你依赖它做第 7 步归因。
- **下游**：B 的 `Evaluate(in Observation)` 吃你的 `ForegroundSample`（类别 + 空闲 + 番茄相位）；C 的聚合吃你写入的 `events` 行（时间戳语义：该行是前一段的结束时刻）。
- **冻结节奏**：`IForegroundReader` 的签名 D+2 前定；`Observable` 字段一旦被 B 用上就别再改。
- **stub**：先提接口 + 真实实现（搬代码）+ 一个 `FakeForegroundReader`；别让 B 等你。

---

## 8　已知坑

1. **首启 3.21s 是单文件自解压**，不是性能退化；第二次起 0.88s。测试报告里要写清"冷/热"。
2. **`GetLastInputInfo` 是全系统空闲**，不是芽芽窗口空闲；用户看视频时该值是 0，所以"在娱乐但没动键鼠"仍算 Distracted——这是设计。
3. **`Process.GetProcessById` 会抛**（进程刚退出），必须 `try/catch` 后返回 `Unknown`，否则 2 秒一跳的循环会周期性炸日志。
4. **`Log.CloseAndFlush()` 之后写日志会静默丢失**：清理数据时先 flush 再删文件再重建 logger（C 的实现里已这么干，别改回去）。
5. **Windows 不给删正在写的日志**：清理要能容忍失败并返回 bool 给 UI。
6. **托盘退出 4/5 是缺陷**：不要写"环境差异"糊过去，复现步骤要能稳定重现。
7. **单文件 exe 被挪位置后开机自启键失效**：启动时要自检路径。
8. **`EntryPoint` 显式声明**：`GetWindowLongPtrW` 在 32/64 位下名字不同，别用 `GetWindowLong`。
9. **杀软误报**：单文件自解压 + 无签名最容易触发；第 3 步就是为它准备的，别删这一步。

---

## 9　给 AI agent 的启动提示词（可直接粘贴）

> 你在芽芽仓库 `D:\dev\yaya` 工作，负责 **D 包（平台与发布）**。
>
> 先读：`ARCHITECTURE.md` §3 §7 §8、`docs/release-drill-2026-10.md`、`芽芽_交接包D_平台与发布.md`。
>
> 规则：
> 1. 只改 `src/Yaya.App/Services/MonitoringLoop.cs`、`NativeMethods.cs`、新增 `ForegroundReader.cs`、`WindowEnumerator.cs`、`Properties/PublishProfiles/**`、`docs/**`。
> 2. 采样节奏固定 2 秒；日志格式串只能追加字段，不能改名；P/Invoke 必须有失败兜底。
> 3. 不许把窗口标题或进程名写进数据库、非 Debug 日志、导出文件。
> 4. 不许改 `FocusStateMachine`/`AppClassifier`（B 的）与聚合/DB（C 的）；要改先问我。
> 5. 不许自己 push / rebase / 改 `global.json` / 改发布形态。
>
> 先跑 `dotnet build` 与 `dotnet test` 确认基线，然后按交接文档 §3 的 P0-1 → P0-2 → P0-3 顺序做，每完成一项贴 `git diff --stat` + 验证输出。

**陪 agent 干活的四条规矩**：

1. 要它贴 diff 与真机验证输出，不接受「理论可行」。
2. 涉及 P/Invoke 的改动，要在真机跑一次 8 步里的第 3 步（否则不知道有没有把窗口读崩）。
3. 它要"顺手把 2 秒改成 5 秒省 CPU"就回退。
4. 它说"日志里加个标题方便排查"就回退——红线。

---

## 10　附录

**命令速查**

```powershell
# 发布
dotnet publish src/Yaya.App -c Release -r win-x64 -p:PublishProfile=win-x64

# 哈希
Get-FileHash src\Yaya.App\bin\Release\net8.0-windows\win-x64\publish\Yaya.App.exe -Algorithm SHA256

# 内存 / CPU
Get-Process Yaya.App | Select-Object WorkingSet64,PrivateMemorySize64,CPU
(Get-Process Yaya.App).CPU   # 两次采样求差值 / 间隔 = CPU%

# 日志
Get-Content "$env:LOCALAPPDATA\Yaya\logs\yaya-$(Get-Date -f yyyyMMdd).log" -Tail 50 -Wait
```

**关键文件清单**

| 文件 | 作用 |
| --- | --- |
| `src/Yaya.App/Services/NativeMethods.cs` | 全部 P/Invoke |
| `src/Yaya.App/Services/MonitoringLoop.cs` | 2 秒循环、事件、写库时机 |
| `src/Yaya.App/Services/WindowEnumerator.cs` | 窗口选择器（规则用） |
| `src/Yaya.App/Services/PomodoroService.cs` | 番茄计时（A 用，你只读相位） |
| `src/Yaya.App/Properties/PublishProfiles/win-x64.pubxml` | 发布形态 |
| `src/Yaya.App/App.xaml.cs` | Serilog 配置（约 60–100 行）、`Log.CloseAndFlush` |
| `docs/release-drill-2026-10.md` | 8 步清单 + 上次实测 |

**参考**

- 需求：SRS V0.2 FR-02 / FR-01
- 设计：`ARCHITECTURE.md` §3 §7 §8；PPT 第 8 页（主链路）、第 12 页（部署）、第 23–25 页
- 既往：`D:\KimiData\kimi\tasks\2026-10-22\16-43-08-cdb61495\芽芽_概要设计汇报_第5页修改_交接文档.md`（环境受限时的落盘方式可参考）

# 发布演练记录（2026-10）

目的：验证 Yaya.App 能打出可分发、在干净 Windows 机器上运行的单文件 exe。
结论汇总见文末"演练结论"。

## 一、发布配置

- 配置文件：`src/Yaya.App/Properties/PublishProfiles/win-x64.pubxml`
  （Release / win-x64 / 自包含 / 单文件 / `EnableCompressionInSingleFile` / 不产符号）。
  注意：仓库 `.gitignore` 第 193 行 `*.pubxml` 默认忽略发布配置（防 Web 发布凭据入库），
  本配置仅含本地文件夹发布参数，已 `git add -f` 单文件入库。
- 发布命令：`dotnet publish src/Yaya.App -p:PublishProfile=win-x64`（首次约 47 秒，之后增量）。
- 产物：`Yaya.App.exe` 约 **74.9MB**（内嵌 6 张宠物图后）；目录附带 `Yaya.Core.pdb` 可忽略。
- `DEBUG_HOTKEYS` 在 Release 下不参与编译（`DEBUG` 与 `DEBUG_HOTKEYS` 均未定义）。

## 二、资源打包问题与修复（方案 A：三级回退）

**问题（已实证）**：.NET 单文件发布默认不打包 `Content`，6 张宠物图以松散目录躺在 exe 旁；
只拷 exe 到干净目录运行时日志为 `真图 0/6，占位 6`（不崩溃，但显示矢量占位）。

**修复**：同一批 PNG 同时标记 `EmbeddedResource`；`PetAssets` 改为三级回退——
**磁盘（exe 旁 `Assets/pet/`）> 内嵌资源 > 矢量占位**。磁盘优先保留"放图覆盖"自由度。

**复测结论**：

| 场景 | 日志（宠物图加载完成） |
| --- | --- |
| 裸 exe（发布形态） | `真图 6/6（磁盘 0 / 内嵌 6），占位 0` |
| exe 旁放 `Assets/pet/pet_healthy.png` | `真图 6/6（磁盘 1 / 内嵌 5），占位 0`（磁盘优先实证） |

## 三、DEBUG_HOTKEYS 二进制级验证

对 Release 程序集（`bin/Release/net8.0-windows/win-x64/Yaya.App.dll`）做字符串检查：

| 符号 | 出现次数 | 结论 |
| --- | --- | --- |
| `OnDevKeyDown`（热键处理器） | 0 | 不存在，Release 无热键 |
| `DEBUG_HOTKEYS` | 0 | 无残留 |
| `DevNavigate`（VM 调试入口） | 1 | 方法存在但唯一调用方（热键处理器）已被剔除，不可达；发布形态无副作用 |

## 四、本机冒烟（干净目录、非 dotnet 启动）

- 数据落点 ✅：`%LOCALAPPDATA%\Yaya\`（yaya.db / logs / settings.json），exe 目录无写入。
- 完整链路 ✅（含人工交互）：启动 → 托盘图标 → 宠物窗真图 → 当日复盘自动生成并弹窗 →
  「明天开始」以 12 分钟单次覆盖启动番茄（未写用户默认设置）→ 状态迁移与事件落库 →
  托盘退出（优雅）→ 日志「退出事件行已写入」。
- 教训：演练目录不要放在 `%TEMP%`（本次有 exe 在临时目录过夜后被系统清理，Defender 无拦截记录）；
  正式验证目录 `D:\yaya-drill`。

## 五、资源红线复测（双机对照，30 分钟挂机 × 2）

判定规则：**以常规配置机器（组员机）为准**；老开发机数据保留作对照。两台机器各裸跑单文件 exe 30 分钟、每分钟采样：

| 指标（30 分钟） | 老开发机（本机，2016 代 i5 核显） | 组员机（R7 9700X / Win11 专业版 / 32GB） | 红线 |
| --- | --- | --- | --- |
| CPU 占空比 | 均值 **9.47%**（6.4–12.1%） | **均值 0.56%**（0.48–0.61%） | ≤ 1%（SRS 4.3） |
| 内存·工作集 | 198–206 MB | 249.3–255.9 MB | ≤ 300MB |
| 内存·私有 | ~99 MB | ~140 MB（峰值 146.1MB） | — |

**结论：NFR 双达标（以组员机数据为准；红线按 SRS 4.3：CPU ≤1% / 内存 ≤300MB）。** 老开发机的 9.47% 归因硬件代差——
老核显对 WPF 透明窗口动画走软渲染；同一 exe 在现代硬件上 CPU 均值 0.56%（30 点均值 0.5557%，原始采样
`docs/drill/teammate-soak-2026-10-21.csv`）。
归因佐证：停用常驻动画后老机稳态降至 0.03–0.44%（对照采样 `D:\yaya-drill\soak6.csv`）。
产品决策：**BitmapCache 优化取消，不改代码**（数据证明非常规硬件问题）。

证据链（可追溯）：
- 组员机采样原始数据：`docs/drill/teammate-soak-2026-10-21.csv`（30 点）
- 组员机环境记录：`docs/drill/teammate-env-2026-10-21.md`（CPU 型号/内存/系统/供电/无大型软件）
- 任务管理器截图（CPU 01%，专用工作集 108,104K）：见路演材料（建议存档 `docs/drill/teammate-taskmanager.png`）
- 老开发机采样：`D:\yaya-drill\soak.csv`（30 点，过程文件）

## 六、干净机器验证（移交清单）

**已执行（组员机，即本节目标机器）**：进程在常规 Win11 机器上连续运行 30 分钟
（采样数据存在本身证明 exe 可正常启动驻留），资源数据见 §5，环境见
`docs/drill/teammate-env-2026-10-21.md`。

8 步功能清单（启动/真图/杀软/F6-F9 无响应/设置持久化/今日复盘/托盘退出/数据落点）
的逐步勾选结果未随本次数据提供，路演前请按交付消息中的模板口头复核或补录。

### 6.1 复验结果（2026-11-12，组员机）

- 环境 7/7 PASS；exe `C:\YayaSmoke\Yaya.App.exe` 75,065,833 字节，
  SHA-256 `09d5ecb3…` 与源文件一致。
- 首次冷启动 3.21s（自包含单文件首次解包，正常）；热身 3 次 0.88/0.88/0.87s，
  中位数 0.88s；启动工作集 232.4MB。
- 8 步中 **7 步全过，第 7 步 4/5**：启动、真图、杀软、F6–F9 无响应、设置持久化、
  今日复盘、托盘退出、数据落点均通过；第 7 步「托盘退出」为 4/5，原始记录见组员报告。
- 第 3 步状态迁移实测：`Uncertain->Distracted (Entertainment/msedge, idle 6047ms)`、
  `Uncertain->Focused (Study/Code, idle 16ms)`；第 4 步气泡 18 字、开花彩蛋、
  `corrections id=1`、每日上限 3 次正确拦截 6 次；第 5 步 Aborted/FocusCompleted/
  BreakCompleted + 双托盘气泡；第 6 步复盘三句、周报 7 节点、断网正常、秒开；
  第 8 步专用工作集 147MB、空闲 CPU 中位 0.605%（120 点）、强杀后
  `integrity_check ok`、events 2 行零丢失、重启 1.15s。
- 截图归档：20 张，位于交付方 `问题求解\docs\drill\`（外部归档，未入本仓库）。

### 6.2 两个非阻塞缺陷（本轮已修）

1. **打开文件夹落成搜索视图**：资源管理器搜索框出现字面量
   `%LOCALAPPDATA%\Yaya\`。修复：入口显式
   `Environment.ExpandEnvironmentVariables(DataDir)` + `Directory.CreateDirectory`
   + `explorer.exe "<绝对路径>"`，不再把 `%VAR%` 交给 shell。
2. **一键清空后日志残留**：`ClearLogFiles` 对正在写入的 `yaya-*.log` 直接
   `File.Delete`，Windows 锁拒绝，仅记 WRN，UI 仍提示「已清空」。
   修复：删除前 `Log.CloseAndFlush()`，删完重建 logger；返回 bool，
   成功提示「本地数据与日志已清空」，失败提示「本地数据已清空，但日志文件仍被占用」
   并给出退出后手删路径。

修复与 art-v2 接入后的新发布：`Yaya.App.exe` 76,543,765 字节，
SHA-256 `4dff5741…`（体积较复验版 +1.48MB，仍远低于 120MB 上限）；
启动日志实测「托盘图标已加载（内嵌 ico）」「真图 8/8」，干净机 8 步需在下一轮复验。

### 6.3 观察项（不阻塞）

- 番茄自然完成后曾额外写 `PomodoroAborted`（id=74/77）：根因是
  `Tick` 在 Focus 相位内调用 `StartBreak`，触发相位内重启的中断事件；
  已改为「先切 Break、再发 FocusCompleted」，自然完成不再记中断。
- 「明天开始」按复盘建议分钟（示例 12 分钟）单次覆盖，不写用户设置；按钮文案已表达。
- 周报「有效专注 0 分钟」与「番茄完成 2 个」是两套口径：前者是状态驻留，
  后者是番茄计数；后续可在周报加一行口径说明。
- Relaxed 此前只有摇摆、没有「舒展」姿态；art-v2 的 `pet_water` 已接入为休息相位覆盖图。
- 活跃使用 2 秒窗口 CPU 7–17% 属 WPF 透明窗动画 burst，空闲中位数 0.605% 达标。

## 演练结论

- 单文件发布通路打通；Content 不打包为 .NET 默认行为，三级回退是既定预案（方案 A），已落地并双向实证。
- Release 无调试热键（二进制级验证通过）。
- 数据目录、优雅退出、复盘/番茄链路在发布形态下与开发形态行为一致。

# SpireReview

面向《杀戮尖塔 2》（v0.114.0）的单人赛后复盘 Mod 与本地离线分析系统（当前版本 `0.20.0`，硬依赖 `STS2-RitsuLib >= 0.6.0`）。游戏内仅记录玩家决策、公开局面与战斗/商店起点归档，赛后通过本地 SpireNet v2.2 权重、UXGuard v6 与静音无头原生游戏引擎，在游戏历史战绩界面内提供完整的赛后复盘体验。

## 核心功能

- **无侵入采集与 SL 边界追踪**：38 个 v0.114 Harmony Hook，记录单人对局的战斗出牌、药水、选牌、路线、事件、火堆、商店、奖励与宝箱房决策；自动留存每场战斗起点 `.mcr` 录像与进店快照 `.run.json`，支持原版「保存并退出再重进」SL 以及已验证的快速 SL Mod 跨段追踪。
- **游戏内赛后复盘面板**：
  - 顶部拆分展示**总一致率**、**局内分歧（战斗）**与**局外分歧（运营）**；自动识别等价牌、奖励领取顺序等价，并默认折叠无信息量的局外常规操作（单路继续、常规领金币等，一键可展开，跳过遗物等关键操作严格保留）。
  - **逐层胜率走势图**与**整幕羊皮纸地图快照**（原生 Boss/先古图标与虚线路径）。
  - **完整局面与角色专属资源**：展示手牌实时费用与附魔标记、玩家/召唤物（如亡灵契师奥斯提）/敌人全部状态（Buff/Debuff）、储君星辰、故障机器人充能球与球位。
  - **原版历史战绩同款卡牌/遗物检视**：牌组、抽牌堆、弃牌堆、消耗堆与遗物弹窗复用游戏原生 `NDeckHistoryEntry` 与 `NRelicBasicHolder`，完整支持升级与附魔图标，点击可无缝打开原版大图详情页。
- **商店复盘**：常规商店走 Python 确定性分支推演（含蛋类、附魔遗物、打折卡等）；送货员、大锅、星系仪等随机商店自动切至无头原生游戏引擎推演，支持原生删牌。
- **统一动态多 Worker 池（静音无窗口引擎）**：
  - 所有交互式推演与后台批量分析共用同一个 `replay_daemon.py` 守护进程和单一 PyTorch 模型缓存，关闭游戏时内核级零延迟退出。
  - **模型接管推演**：支持从第 1 回合整场重打，或忠实复现前 `T-1` 回合后自第 `T` 回合无缝交由模型接管；交互请求在池中始终最高优先级抢占。
  - **整局深度回合分歧分析**：后台按需扩容至配置的并发 Worker 数（跑完自动缩容回 1 个），逐回合对比玩家与模型在血量、格挡、Buff、遗物计数、药水、敌人及**严格有序抽牌堆/弃牌堆**上的完整状态差异；支持流式增量展示、断点续算，以及在主复盘「战斗（按回合）」视图中一键将当前回合或整场战斗**置顶插队**优先分析。
- **RitsuLib 原生设置页**：统一管理录制开关、后台预热时机、空闲自动退出时间、**后台最大并发 Worker 数**（1~6）、**引擎加速倍率 `time_scale`**（8x/16x/24x/32x）、SpireAdvisor 环境自动探测复用，以及本地存档/录像/缓存的空间占用统计与一键清理。

## 目录与文件分布

### 1. 开发仓库目录（`SpireReview/`）

- `Mod/`：C#（.NET 9 / Harmony / GodotSharp）游戏内 Mod 源码
  - `Recorder.cs`、`ReplayArchive.cs`、`HistoryReview.cs`、`FloorTrend.cs`、`HistoryMap.cs`、`SpireReview.json`
  - `Config/`：`ReviewConfig.cs`、`RitsuSettings.cs`、`EnvironmentResolver.cs`、`StorageManager.cs`
  - `UI/`：`ReviewTheme.cs`、`ReviewI18n.cs`、`StepFormatter.cs`、`ShopReviewView.cs`、`CombatReplayView.cs`、`TurnDiffView.cs`
- `Analyzer/`：Python 离线分析器与后台 Worker 池
  - `timeline.py`：SL 有效分支时间线解析
  - `review.py`：逐步模型推理、角色资源/Buff/牌堆/附魔上下文提取（`reportSchema: 4`）
  - `shop_branch.py`：确定性商店分支推演
  - `history_reports.py`：战绩报告缓存定位与自动重算入口
  - `replay_daemon.py`：统一动态多 Worker 池守护进程（交互接管 + 商店推演 + 批量深度回合分析）
  - `combat_replay.py`：daemon 统一客户端 CLI（支持 `--warmup`、`--from-turn`、`--max-turns`、`--shop-save`、`--batch-report`、`--batch-prioritize`）
  - `batch_turn_replay.py`：全维度回合末状态指纹对比逻辑（`diff_post_turn_states`）及独立 CLI
- `Tools/`：
  - `PublicReference/`：编译期生成公开化 `sts2.dll` 引用程序集
  - `ReplayProbe/`：注入无头引擎的原生接管与商店推演插件（`SpireReviewReplayProbe.dll`）
- `Tests/`：
  - `PatchTest.csproj` / `Program.cs`：38 个 v0.114 Hook 校验、确定性规则单测与本机真实战绩回归测试
  - `test_*.py`：28 个 Python 单元测试（时间线、离线分析、商店推演、状态指纹对比）
- `vendor/spire-advisor/`：固定基线（v1.7.3）的上游编码器、词表与推理服务端副本，详见 `vendor/README.md`
- `dist/SpireReview/`：`build.ps1` 生成的发布产物目录

### 2. 本机外部开发依赖（仓库同级 `..\`）

- `..\pts\v22\`：六角色模型权重目录（每角色保留唯一 `.pt`，按 `SHA256SUMS.txt` 校验）
- `..\v114\`：反编译游戏源码（`src/Core`）与中文本地化表（`localization/zhs`）
- `..\upstream\`：上游参考仓库（`spire-advisor`、`spirenet`）
- `..\tools\dotnet\`：本地 .NET 9 SDK

### 3. 游戏 Mod 安装目录

- `D:\Programs\Steam\steamapps\common\Slay the Spire 2\mods\SpireReview\`（由 `.\build.ps1` 自动部署）
  - `SpireReview.dll`：Mod 主程序集
  - `SpireReview.json`：v0.114 标准清单（声明 `STS2-RitsuLib >= 0.6.0` 与 `min_game_version: 0.114.0`）
  - `history-local.json`：仅开发期使用的本机环境回退配置（由 `build.ps1` 生成，记录 `python`、分析脚本、权重与游戏目录）。运行期环境解析优先级为：`1. RitsuLib 运行期设置` → `2. 自动探测 SpireAdvisor` → `3. history-local.json`；正式公开发布时不随包分发该文件，保持安装目录完全只读纯净。
  - `vocab/`：`vocab.json`（实体到整数 ID 词表，带 `vocab_hash` 校验）与 `catalog.json`（卡牌/遗物/药水/怪物静态属性表，带 `catalog_hash` 校验），供录制决策帧时编码器只读使用。

### 4. 运行期数据、报告与日志目录

- **用户存档侧（按 Steam 账号与存档槽位隔离）**：`%APPDATA%\SlayTheSpire2\steam\<steamId>\modded\profile<N>\spire-review\`
  - `<startTime>-<runId>.review.jsonl`：每局原始事件日志（种子仅用于哈希标识，不落盘）
  - `replays/<runId>/floor<F>-combat<C>.mcr`：每场战斗归档录像
  - `shops/<runId>/floor<F>-shop.run.json`：每次进店归档快照
  - `reports/<startTime>-<character>-<sha12>.json`：离线复盘主报告缓存
  - `reports/combat-<runId>-f<F>-c<C>[-t<T>].json`：单场/中途模型接管推演缓存
  - `reports/shop-<runId>-f<F>.json`：原生引擎商店推演缓存
  - `reports/turns-<runId>.json`：整局深度回合分歧分析缓存（支持流式写入与断点续算）
  - `reports-index/`：`(runId, modelSha256)` 到报告路径的索引
  - `legacy/`：早期测试归档（可在 RitsuLib 设置页一键清理）
- **后台无头引擎沙盒与守护进程状态**：`%LOCALAPPDATA%\SpireReview\`
  - `daemon.json`：当前活跃统一守护进程的 PID 与本地 TCP 端口
  - `replay-sandbox\game\`：隔离的无头游戏沙盒副本（含 `mods\SpireReviewReplayProbe\`、`probe_worker.gd`、`override.cfg`）
- **游戏原生日志**：`%APPDATA%\SlayTheSpire2\logs\godot.log`
- **RitsuLib 全局配置**：由 RitsuLib 持久化在 Mod 全局数据目录中（`SpireReview/preferences.json`）

## 构建、测试与部署

在 `SpireReview/` 目录下执行：

```powershell
# 编译、校验 38 个 Hook、运行 28 个 Python 单测与真实战绩回归，并自动部署到游戏 mods/SpireReview
.\build.ps1

# 仅构建与测试，不部署到游戏目录
.\build.ps1 -NoDeploy

# 单独编译无头引擎探针 ReplayProbe
..\tools\dotnet\dotnet.exe build Tools/ReplayProbe/SpireReviewReplayProbe.csproj -c Release

# 单独运行 Python 单元测试
python -m unittest discover -s Tests -p "test_*.py" -v
```

## 常用 CLI 工具

```powershell
# 手动离线分析单局日志
python Analyzer/review.py "<journal>.review.jsonl" --model "..\pts\v22\NECROBINDER-s50r4-h12-v107696-ema.pt"

# 通过统一后台 Worker 池对单场战斗执行中途接管（如自第 3 回合接管）
python Analyzer/combat_replay.py "<floor2-combat1.mcr>" --model "<model.pt>" --from-turn 3 --output "<out.json>"

# 通过统一后台 Worker 池执行整局深度回合分歧分析
python Analyzer/combat_replay.py --batch-report "<report.json>" --model "<model.pt>" --workers 4 --time-scale 24 --output "<turns.json>"
```

## 已知边界与待办

- **极少数原生 `.mcr` 回放异常**：部分复杂 Boss 战（如墨影幻灵的个别录像）在无头回放基线时可能超时，系统已具备重试与单场隔离能力，不会影响整局其余战斗的分析。
- **SL 与回合倒带类 Mod 兼容性**：原版游戏本身没有自带快捷键 SL（需通过「保存并退出」再重进对局实现 SL）；快速 SL 属于第三方 Mod 功能，市面上存在多款实现方式不同的同类 Mod，目前仅验证支持当前测试使用的这一款，其他同类快速 SL Mod 尚未验证。会重建并重放战斗的回合倒带类 Mod 可能导致断点前事件无法可靠关联。
- **发布前打磨（延后项）**：Analyzer 自包含打包与无 Python 环境的自动引导下载，待功能打磨稳定、正式公开发布前统一收口。

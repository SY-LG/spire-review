# SpireReview

面向《杀戮尖塔 2》（v0.115.0）的单人赛后复盘 Mod 与本地离线分析系统（当前版本 `0.22.0`，硬依赖 `STS2-RitsuLib >= 0.6.0`）。游戏内仅记录玩家决策、公开局面与楼层/战斗/商店起点归档，赛后通过本地 SpireNet v2.2 权重、UXGuard v6 与静音无头原生游戏引擎，在游戏历史战绩界面内提供完整的赛后复盘与任意节点重玩体验。

## 核心功能

- **无侵入采集与完整房间归档**：45 个 Harmony Hook 与 31 个 Observation Hook，记录单人对局的战斗出牌、药水、选牌（含工具箱、卷轴箱等多选/捆绑界面）、路线、事件、火堆、商店、战后奖励与宝箱房决策；自动留存每场战斗起点 `.mcr` 录像、进店快照以及每层进房/战后 `.run.json` 存档。支持原版「保存并退出再重进」无损跨段追踪；若检测到非官方倒带/重载引起的时间线缺口，仅在顶部以提示徽章标注。
- **游戏内赛后复盘面板**：
  - 支持自由拖拽与缩放窗口、固定位置翻页与分歧跳转按钮，以及文本自动缩字防截断；顶部统一以 `分歧数/总数（一致率）` 格式展示**总一致率**、**局内分歧**、**局外分歧**与**回合分歧**。
  - 自动识别完整卡牌签名等价（含费用、附魔、变量等）与奖励顺序等价，默认折叠无信息量的局外常规操作（单路继续、常规领金币、宝箱开箱等，一键可展开，跳过遗物等关键操作严格保留）。
  - **逐层胜率走势图**与**整幕羊皮纸地图快照**（原生 Boss/先古图标与虚线路径）。
  - **完整局面与原版同款检视**：展示手牌实时费用与附魔标记、玩家/召唤物（如亡灵契师奥斯提）/敌人全部状态（Buff/Debuff、同名敌人自动编号与已死亡标注）、储君星辰、故障机器人充能球与球位；牌组、各牌堆与遗物弹窗复用原生 `NDeckHistoryEntry` 与 `NRelicBasicHolder`，支持直接打开原版大图详情。
- **原生引擎局外独立推演（商店 / 火堆 / 战后奖励）**：
  - **商店总览内嵌主面板**：默认将原生引擎商店推演与玩家结果合并展示（仍保留逐操作视图），常规商店支持确定性分支推演，含随机效果商店自动切至无头原生游戏引擎，支持完整地图上下文与原生删牌。
  - **战后奖励独立推演**：当奖励领取顺序可能影响模型决策时自动触发（保留 SpireNet `AutoGold` 规则与完整地图上下文），按最终金币/遗物/药水/牌组双向校验等价或分歧，后台完成后实时刷新顶部汇总与分歧筛选。
  - **条件火堆推演**：在玩家与模型火堆选择分歧且存在额外信息（如锻造具体卡牌、微型帐篷多选等）时后台自动推演并展示结果。
- **统一动态多 Worker 池（静音无窗口引擎）**：
  - 所有交互式推演与后台批量分析共用同一个 `replay_daemon.py` 守护进程和单一 PyTorch 模型缓存，关闭游戏时自动中止批量任务、清理全部无头 Worker 并内核级退出。
  - **模型接管推演**：支持从第 1 回合整场重打，或忠实复现前 `T-1` 回合后自第 `T` 回合无缝交由模型接管（含事件内战斗与回合末血量/敌人/永久牌组变化对比）；交互请求在池中始终最高优先级抢占。
  - **整局深度回合分歧分析**：后台按需扩容至配置的并发 Worker 数（跑完自动缩容回 1 个），逐回合对比玩家与模型在血量、格挡、Buff、遗物计数、药水、敌人及严格有序抽牌堆/弃牌堆上的完整状态差异；内置可折叠实时 Worker 状态面板、流式增量展示、断点续算、逐局耗时归档（`timing-history.jsonl`），以及「战斗（按回合）」视图中一键**置顶插队**优先分析。
- **任意节点隔离重玩（练习模式 `PracticeBranch`）**：支持从复盘面板任意楼层、战斗任意回合或战斗外（商店/多页事件/奖励）第 K 步一键进入实战重玩，通过独立练习存档 `spire_review_practice.save` 与正式存档槽位完全隔离，不污染玩家原存档与历史战绩。
- **RitsuLib 原生设置页**：统一管理录制开关、后台预热时机、空闲自动退出时间、后台最大并发 Worker 数（1~6）、引擎加速倍率 `time_scale`（8x/16x/24x/32x）、单场模型接管超时上限（默认 180s 可自定义）、SpireAdvisor 环境自动探测复用，以及本地存档/录像/缓存的空间占用统计与一键清理。

## 目录与文件分布

### 1. 开发仓库目录（`SpireReview/`）

- `Mod/`：C#（.NET 9 / Harmony / GodotSharp）游戏内 Mod 源码
  - `Recorder.cs`、`ReplayArchive.cs`、`PracticeBranch.cs`、`HistoryReview.cs`、`FloorTrend.cs`、`HistoryMap.cs`、`SpireReview.json`
  - `Config/`：`ReviewConfig.cs`、`RitsuSettings.cs`、`EnvironmentResolver.cs`、`StorageManager.cs`
  - `UI/`：`ReviewTheme.cs`、`ReviewI18n.cs`、`StepFormatter.cs`、`ShopReviewView.cs`、`RestReviewHelper.cs`、`RewardReviewHelper.cs`、`CombatReplayView.cs`、`TurnDiffView.cs`
- `Analyzer/`：Python 离线分析器与后台 Worker 池
  - `version_compat.py`：统一版本号与缓存最小兼容版本阈值
  - `timeline.py`：SL 有效分支时间线解析
  - `review.py`：逐步模型推理、角色资源/Buff/牌堆/附魔上下文提取
  - `shop_branch.py`：确定性商店分支推演
  - `history_reports.py`：战绩报告缓存定位与自动重算入口
  - `replay_daemon.py`：统一动态多 Worker 池守护进程（交互接管 + 商店/火堆/战后奖励推演 + 批量深度回合分析）
  - `combat_replay.py`：daemon 统一客户端 CLI（支持 `--warmup`、`--from-turn`、`--max-turns`、`--shop-save`、`--rest-save`、`--reward-save`、`--batch-report`、`--batch-prioritize`、`--shutdown`）
  - `batch_turn_replay.py`：全维度回合末状态指纹对比逻辑（`diff_post_turn_states`）及独立 CLI
- `Tools/`：
  - `PublicReference/`：编译期生成公开化 `sts2.dll` 引用程序集
  - `ReplayProbe/`：注入无头引擎的原生接管与房间推演插件（`SpireReviewReplayProbe.dll`）
- `Tests/`：
  - `PatchTest.csproj` / `Program.cs`：45 个 Harmony Hook + 31 个 Observation Hook 校验与日志回放单测
  - `test_*.py`：40 项 Python 单元测试（时间线、离线分析、商店推演、状态指纹对比、批量分析缓存与容错）
- `vendor/spire-advisor/`：固定基线（v1.9.0）的上游编码器、词表与推理服务端副本，详见 `vendor/README.md`
- `docs/`：深度分析耗时记录（`deep-analysis-timing.md`）等开发文档
- `dist/SpireReview/`：`build.ps1` 生成的发布产物目录

### 2. 本机外部开发依赖（仓库同级 `..\`）

- `..\pts\v22\`：角色模型权重目录（每角色保留唯一 `.pt`，按 `SHA256SUMS.txt` 校验）
- `..\v115\`：反编译游戏源码（`src/Core`）与中文本地化表（`localization/zhs`）
- `..\upstream\`：上游参考仓库（`spire-advisor`、`spirenet`）
- `..\tools\dotnet\`：本地 .NET 9 SDK

### 3. 游戏 Mod 安装目录

- `D:\Programs\Steam\steamapps\common\Slay the Spire 2\mods\SpireReview\`（由 `.\build.ps1` 自动部署）
  - `SpireReview.dll`：Mod 主程序集
  - `SpireReview.json`：Mod 清单（声明 `STS2-RitsuLib >= 0.6.0` 与 `min_game_version: 0.115.0`）
  - `history-local.json`：仅开发期使用的本机环境回退配置（由 `build.ps1` 生成，记录 `python`、分析脚本、权重与游戏目录）。运行期环境解析优先级为：`1. RitsuLib 运行期设置` → `2. 自动探测 SpireAdvisor` → `3. history-local.json`；正式公开发布时不随包分发该文件，保持安装目录完全只读纯净。
  - `vocab/`：`vocab.json` 与 `catalog.json`（带哈希校验），供录制决策帧时编码器只读使用。

### 4. 运行期数据、报告与日志目录

- **用户存档侧（按 Steam 账号与存档槽位隔离）**：`%APPDATA%\SlayTheSpire2\steam\<steamId>\modded\profile<N>\spire-review\`
  - `<startTime>-<runId>.review.jsonl`：每局原始事件日志（种子仅用于哈希标识，不落盘）
  - `replays/<runId>/floor<F>-combat<C>.mcr`：每场战斗归档录像
  - `shops/<runId>/floor<F>-shop.run.json`：每次进店归档快照
  - `saves/<runId>/floor<F>.run.json` 与 `floor<F>.post.run.json`：每层进房前与战后归档快照（供火堆/奖励推演与练习模式重玩）
  - `reports/<startTime>-<character>-<sha12>.json`：离线复盘主报告缓存
  - `reports/combat-<runId>-f<F>-c<C>[-t<T>].json`：单场/中途模型接管推演缓存
  - `reports/shop-<runId>-f<F>.json`、`rest-<runId>-f<F>.json`、`reward-<runId>-f<F>.json`：原生引擎商店/火堆/战后奖励推演缓存
  - `reports/turns-<runId>.json`：整局深度回合分歧分析缓存（支持流式写入与断点续算）
  - `reports-index/`：`(runId, modelSha256)` 到报告路径的索引
  - `timing-history.jsonl`：深度分析逐局耗时统计归档（清理报告缓存时保留）
- **后台无头引擎沙盒与守护进程状态**：`%LOCALAPPDATA%\SpireReview\`
  - `daemon.json`：当前活跃统一守护进程的 PID、本地 TCP 端口与会话令牌
  - `replay-sandbox\game\`：隔离的无头游戏沙盒副本（含 `mods\SpireReviewReplayProbe\`、`probe_worker.gd`、`override.cfg`）
- **练习模式独立存档**：与正式 `current_run.save` 隔离的 `spire_review_practice.save`
- **游戏原生日志**：`%APPDATA%\SlayTheSpire2\logs\godot.log`
- **RitsuLib 全局配置**：由 RitsuLib 持久化在 Mod 全局数据目录中（`SpireReview/preferences.json`）

## 构建、测试与部署

在 `SpireReview/` 目录下执行：

```powershell
# 编译、校验 45 个 Harmony Hook + 31 个 Observation Hook、运行 40 项 Python 单测，并自动部署到游戏 mods/SpireReview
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

# 通过统一后台 Worker 池执行商店 / 火堆 / 战后奖励独立推演
python Analyzer/combat_replay.py --shop-save "<floor-shop.run.json>" --model "<model.pt>" --output "<out.json>"
python Analyzer/combat_replay.py --rest-save "<floor.run.json>" --model "<model.pt>" --output "<out.json>"
python Analyzer/combat_replay.py --reward-save "<floor.post.run.json>" --model "<model.pt>" --output "<out.json>"

# 通过统一后台 Worker 池执行整局深度回合分歧分析
python Analyzer/combat_replay.py --batch-report "<report.json>" --model "<model.pt>" --workers 3 --time-scale 32 --output "<turns.json>"
```

## 已知边界与待办

- **SL 与回合倒带类 Mod 兼容性**：SpireReview 面向常规无 SL 或仅使用原版「保存并退出再重进」的对局；第三方快速 SL 或回合倒带类 Mod 若绕过常规保存/重载流程，可能造成断点前后事件缺口，界面会以徽章提示对应位置结果可能不准确。
- **发布前打磨（延后项）**：Analyzer 自包含打包与无 Python 环境的自动引导下载，以及基于更多真实对局耗时数据进一步微调深度分析 ETA 估算权重。

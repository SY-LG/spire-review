# SpireReview 项目交接

更新于 2026-12-06。面向在 SYLG 的 Windows 机器上继续开发、安装和排错的人。下文所有游戏 API 均指 v0.114.0。仓库根 README 按版本保留了早期调查，判断当前能力时应结合本文、源码和对应报告。

## 一、接手时的状态

- 记录器及游戏内复盘 0.12.0，Python 分析器 0.8.0，默认使用作者发布的 SpireNet v2.2 本地权重及 UXGuard v6。游戏内只记录玩家操作。模型在赛后由独立 Python 进程运行。
- 用户已在游戏内确认历史战绩入口、逐层胜率图、整幕地图、商店复盘与楼层内分阶段导航可用。商店独立推演已回填 5 份有商店的报告，21 家中 14 家完成到离店，7 家保留可验证前缀。具体中止点见第七节。
- 最近一次开发验证通过 37 个游戏钩子检查及 23 项 Python 测试。用户界面验收、公开帧回归、真实权重推理各自验证不同内容；六角色均可使用本地权重，实局覆盖以已有样本为准。
- 本地项目位于 main，核查时 HEAD 为 df21bdb7720b9182904be7cef7b5201addd1e388，无 origin，有未提交工作。接手请保留整个工作树；单独签出这个 HEAD 无法获得本文描述的全部功能。
- 安装目录核查有一处版本标记差异：已安装 DLL 与 dist 的 DLL SHA-256 相同（331609bcefa0dfd320396f5639bf7f403d481465a2dc73321a64e0338a7696bf），安装目录的 JSON 清单仍写 0.10.0，dist 清单为 0.12.0。下次更新时覆盖整个发布目录即可。本次交接未改安装目录。

## 二、本机位置

下表中的 W、P、S 分别代表工作区、项目根和 modded 存档根。后文的项目文件均相对 P。

| 用途 | 当前绝对路径或相对位置 |
|---|---|
| W · 总工作区 | `C:\Users\lenovo\Desktop\Slay the Spire 2` |
| P · 独立 Git 项目 | `C:\Users\lenovo\Desktop\Slay the Spire 2\SpireReview` |
| 游戏与实际运行程序集 | `D:\Programs\Steam\steamapps\common\Slay the Spire 2\SlayTheSpire2.exe`，同目录 `data_sts2_windows_x86_64\sts2.dll` |
| 游戏 Mod 安装目录 | `D:\Programs\Steam\steamapps\common\Slay the Spire 2\mods\SpireReviewRecorder` |
| Mod 构建产物 | `P\dist\SpireReviewRecorder`，含 DLL、清单、history-local.json、vocab、上游许可证 |
| 反编译游戏源码 | `W\v114\src\Core`。v111、v113 是其他研究材料，本项目只看 v114 |
| 上游运行所用源码副本 | `P\vendor\spire-advisor`；清单 `P\vendor\UPSTREAM.sha256`；适配说明 `P\vendor\README.md` |
| 当前 / 旧权重 | `W\pts\v22`、`W\pts\v21`。当前目录含六个 .pt 和 SHA256SUMS.txt；用户自行下载权重 |
| 工具链 | `D:\Programs\Python\Python310\python.exe`、`W\tools\dotnet\dotnet.exe`（.NET 9 SDK）、`W\tools\dotnet-home` |
| S · 存档根 | `C:\Users\lenovo\AppData\Roaming\SlayTheSpire2\steam\76561198981666837\modded` |
| 一局的原始日志 | `S\profile2\spire-review\` 或 `S\profile3\spire-review\` 下的 `<开始时间>-<runId>.review.jsonl` |
| 原生历史、原生录像 | 对应 profile 的 `saves\history`、`replays`。原生历史提供入口和结局；旧局的逐步观察需要记录器日志 |
| 报告、索引与回归 | `P\reviews-v22`；相应日志目录中的 `reports-index`；`P\Tests\fixtures`；另有 `W\SpireReview-local-replays` 的开发用 .mcr、执行帧及校验结果 |

**上游 clone 的实际位置。** 以下目录已用 Git 核对 HEAD 和 origin。它们在 `C:\Users\lenovo\AppData\Local\Temp` 下，系统清理临时目录后可能消失。构建使用 P 内的 vendor 副本。

| Temp 下的目录 | 仓库与本地 HEAD | 用途 |
|---|---|---|
| `spire-src-0R7Wf4\spire-advisor` | SpireAdvisor · `7dbeca68faed29c100c9895422b6f6b3d2c0b118` | 当前复用基线 v1.7.3 |
| `spire-src-0R7Wf4\spirenet` | SpireNet · `192d5c650e8156481db515c67fc5fa182e6c7a13` | v2.2 标签、模型格式与发布历史核对 |
| `spire-audit-ovy2tx\spire-advisor` | SpireAdvisor · `5ee19efb6a881a64a13aa5c5f99d633559843925` | 调研用 v1.7.4，包含原生顶栏实时胜率功能 |
| `spire-audit-ovy2tx\spirenet` | SpireNet · 同一 v2.2 提交 | 对照用 clone |
| `spire-sync-NETuOx` | SpireAdvisor · 同一 v1.7.3 提交 | 同步时的 Git 副本 |

上游地址：[SpireAdvisor](https://github.com/YuuLuo/spire-advisor) · [SpireNet](https://github.com/YuuLuo/spirenet) · [v2.2 权重发布](https://github.com/YuuLuo/spirenet/releases/tag/v2.2)。若临时 clone 已清理，可在新位置仅 clone 源码并 checkout 表内 SHA；复现实验无须下载新权重。

## 三、目标和已定设计

主要用途是单人 NoSL、全角色赛后复盘，最初以骨妹验证。支持单人标准局，以及单人、无修改项的 A10 自定义标准局。其他模式能否录到部分诊断信息与是否适合模型推理是两个独立问题。安装时无需 SpireAdvisor 本体，不自训模型，不向对局展示建议或代玩家操作。

复盘的基本单位是一次可辨认的决策：展示当时公开局面、合法选项、玩家已确认的选择、UXGuard 修正后的模型首选及偏好概率。界面只展示一套推荐，保留 guardEvent、guardReason 供排错。动作概率表示模型在该步的偏好，P(win) 表示该局面的模型估计。相邻估值的差不能归因于单个操作；分歧不能直接记作失误。

用户提出的四个层次依次是局外选择、战斗某一帧、整场战斗由模型重打、从指定节点接管推演。目前前两项已落地，商店有独立购物分支。整场战斗改打法、任意节点分支仍是后续项目。公开观察不含可恢复游戏所需的一切，也不能把后续牌序、未来随机结果或另一分支的补货提前提供给模型。

## 四、从输入到落盘

1. **事件触发。** Advisor 原有 InputLog 会收集操作，定时扫描再把输入匹配到上一决策；同一窗口的多个不同输入可能得到 -1。log_decisions 和 dump_frames 是参考。本项目以输入、队列、选牌、房间动作及存档钩子关联实际事件；Scanner 用于在事件现场构造决策。
2. **战斗。** 区分尝试提交、接受入队、执行、取消/异常、最终确认。票据 (segment, action) 将队列事件与牌实例、目标、执行帧连接。玩家明确希望按「这张牌开始执行的局面」比较。0.8.0 起在 CardModel.SpendResources 的扣费前、牌与目标检查后捕获，配合 OnPlayWrapper 等执行证据。结束回合以游戏的实际回合结束通知确认。提交顺序和结算顺序可以不同。
3. **选牌、药水。** 打牌或用药途中弹窗单独成步；开窗保留候选和稳定身份，确认结果通过 choiceId 与实例/索引校验。多选按最终确认的集合计一次，展示初始候选优先级，中间勾选、撤选不单独评分。战斗用药以移除药水前的局面记录；能力药水的三选一另有一步。新版另记商店主动丢药及动作结束后的确认。
4. **存档与 SL。** 正式数据每局一个 JSONL。未持久化的事件先放内存，捕获原生存档边界，在底层保存成功后提交批次；整局结束单独提交。读档丢弃未提交尝试，通过存档指纹、批次 parent 和游标定位有效历史。读取旧备份时物理文件可能含多条分支，必须通过 Analyzer/timeline.py 的 resolve 还原有效序列。无法匹配、末行不完整等情况留下缺口。公共 godot.log 仅用于排查运行错误；可在 profile 的 spire-review 下建 diagnostics.enabled，在下次开局/续局记录分次尝试。
5. **缺口语义。** decision_gap 表示观察或操作关联缺失。动作取消、对应对象不符、多个结果或无确认分别保留原因；模型因权重不兼容而 unavailable 则是另一类问题。不能把这些记录算作分歧。皮皮倒带的战斗内回合回退会重建并重放战斗；要求完整时间线的实测请避开该功能。普通 F5 快速 SL 走存档检查点逻辑。

日志包含对局标识、角色、模式、进阶、修改项、游戏与记录器标识、楼层/战斗/回合、分段序号、公开帧、动作行及结果。runId 由开始时间、角色与种子计算摘要，日志头不写明文种子。观察格式保存编码器提交、schema、resetFlags、词表/目录哈希；模型身份和分析器版本写在独立报告中。同一日志可换兼容模型重算。

## 五、上游、模型和离线流程

- 主要复用 Advisor 的 mod/HostSrc 公开编码器、游戏侧 Scanner/Capture、server/infer.py、server/spire 和 server/ux_guard.py。上游 InputLog、FrameSource、Advisor 的推荐/日志流程是设计参照。本地适配见 Recorder/EncoderBridge.cs、PublicFrames.cs、ExecutionDecision.cs 和 vendor/README.md。保留 MIT / Copyright (c) 2026 YuuLuo；独立 Modelib 组件未引入。交接时对过 Git blob，vendor 的 infer.py、ux_guard.py、cycle.py 与固定基线相符。
- 更新采用固定提交、主动查发布说明和 commit history、审查核心代码、实测后升级。优先整体同步兼容版本，记录复用清单、原始哈希及本地改动。v1.7.4 调研副本和 v2.2 权重标签分别属于两个仓库，两者不能混作同一版本号。只换兼容权重时可沿用记录端；网络或 UXGuard 变化通常影响分析器；公开观察或游戏 API 变化才要求重验采集端。
- 早期一次分析出现 556 个 unavailable、6 个 decision_gap；前者涉及权重需要的观察格式。不能仅靠 .pt 文件名或发布日期判断兼容性。当前设计同一决策扫描一次，分别编码 Calc3（16775963）与 Calc6r4（134216475），兼顾发布权重和后续方向；静默、机器人另有旧权重专用格式。动作表、步号、候选及 episode 要一致。必要字段不存在时报告不兼容，保留旧模型重算的可能。
- v2.2 六角色为 IRONCLAD、SILENT、DEFECT、REGENT、NECROBINDER、FOOL。每个角色在默认目录保留唯一匹配的 .pt，以目录内 SHA256SUMS.txt 核对文件。骨妹验收权重为 NECROBINDER-s50r4-h12-v107696-ema.pt。
- 打开历史页「分享」旁的「赛后复盘」时，只解析所选历史，通过 runId 与权重 SHA-256 匹配缓存；已有报告直接读，未命中才启动赛后推理。分析器按有效序列重建公开历史、循环限制、上一确认动作和 UXGuard 状态，遇断层重置并标记。viewer.html 打开已生成的 JSON，可选多份；浏览网页本身不批量调用模型。
- UXGuard 涵盖奖励领取顺序、已跳过奖励、无意义丢药和安全毒杀等。丢药按场景、遗物和药水栏判断。当前版本为娇嫩蕨草 DELICATE_FROND 留有非战斗例外，BELT_BUCKLE 有战斗例外，PETRIFIED_TOAD 有非战斗满栏例外。普通商店会检查满栏、可买药水及获取限制，也追踪本店刚买的药水。调试最终推荐时一起看模型动作表、guard 原因和历史状态。

## 六、界面及代码入口

| 接手事项 | 首先阅读 |
|---|---|
| 入队、执行、目标、事件票据 | Recorder/Recorder.cs、ManualPlay.cs、ExecutionDecision.cs、PotionInputs.cs |
| 公开观察、格式、手牌选择 | Recorder/PublicFrames.cs、EncoderBridge.cs、HandOptions.cs |
| 地图、事件、奖励、商店、宝箱 | Recorder/RoomInputs.cs、TreasureInputs.cs |
| 存档边界、SL 分支与有效事件序列 | Recorder/Checkpoints.cs、RunJournal.cs、Analyzer/timeline.py |
| 权重选择、报告索引与逐步推理 | Analyzer/history_reports.py、review.py |
| 游戏历史入口、阶段导航、商店页 | Recorder/HistoryReview.cs |
| 逐层胜率、整幕地图、购物分支 | Recorder/FloorTrend.cs、HistoryMap.cs、Analyzer/shop_branch.py |
| 网页复盘、开发工具与测试 | Analyzer/viewer.html、names-zh.js、Tools/ReplayProbe/README.md、Tests/、build.ps1 |

历史页按楼层、阶段、步骤导航，战斗过程、战后奖励、商店和路线选择分别显示。逐层胜率图使用选择下一层房间前的模型估值，可点击跳转；缺失处断线，终局实际结果单列。网页保留分歧筛选与操作过程。

地图按钮打开当时整幕的只读地图，展示已经走过的路线、当前位置、我的选择和模型推荐；未知房间保留问号。profile3 样例的 8 个选路帧各有 64 个节点、80 条边，第 1 层玩家选 (2,1)、模型选 (5,1)。游戏原生 NMapScreen 依赖 NRun、顶栏和投票同步器。当前使用历史界面自己的布局并复用原生普通房间图标，用户已接受。后续可调整背景、点状连线和布局以贴近游戏美术。

商店页显示开店货架、金币、价格、药水栏、实际购买顺序、每步模型首选。0.11.0 起记录打开货架时的状态；老报告以首次可验证的商店决策代替。独立推演从当时的历史、循环及 UXGuard 状态另开分支；每次购物、丢药、选删牌后都重新生成或核对公开局面并推理。玩家与模型前缀相同且输入已确认时可使用连续记录中的结算结果；分歧后不能再接回玩家未来的货架。送货员在分歧后的另一种随机补货仍需额外状态和可靠结算。shopBranch 的 complete 表示已离店，partial 保留已完成前缀，pending 是尚未结算的选择。

## 七、验收、固定样本与未解决问题

| 验证内容 | 结论与复查位置 |
|---|---|
| 骨妹、F5、嵌套选牌 | 多次快速 SL 后最终有效历史按存档保留。雕琢打触发选牌前，用户用鼠标宏亦未实际打出第二张打击；该次没有第二次成功操作符合实测。另测过打击→黑暗镣铐、商店及事件房选牌。多选只按最终确认计步 |
| 实际出牌时机 | Tools/ReplayProbe 在隔离的游戏环境跑原生战斗录像，并用原生 checksum 检查。此前用骨妹 33 层和静默 49 层验证过共 83 次手动出牌。开发用回放驱动独立于正式记录 Mod |
| profile3 骨妹短局 | reviews-v22/profile3-1796512047-NECROBINDER.json，9 层落败，113 步。最终战开局用能力药水及后续选牌曾漏显；以原生录像的 57 个状态校验补回两次用药和两次选牌，步骤 82、83、89、90 标有 verified_combat_replay。直接用原始日志重新生成同名报告会丢失这些恢复结果。改报告应按 runId、segment、action、楼层和动作表核对，只补新字段，并保留 recovery 和原有推荐 |
| 同局第 7 层商店 | 双方从 455 金开始。玩家「能力药水→三角铃鼓→取回→无色药水」，余 88 金；模型「无色药水→取回→能力药水→删一张打击→百年积木」，余 60 金。第二次模型决策的实际分支余额为 403 金。用户已实测商店显示和阶段导航通过 |
| 商店帧回归 | Tests/fixtures/v114-shop-public.json 与 Tests/test_shop_branch.py 对照真实购买后的公开帧、机器人原生删牌候选及付款后牌组；另测丢药腾槽再买、第一次分歧后独立推理、上下文隔离及送货员中止 |
| 21 家中的 7 个部分结果 | 骨妹 1796415511 第 30 层、机器人 1796360359 第 30 层停在药水；骨妹 1796336037 第 39、46 层停在附加观察；静默 1796365146 第 31、38 层及机器人 1796360359 第 20 层停在遗物获得效果。逐条原因与待结算商品以对应报告为准 |
| 历史缺口 | 旧局曾讨论 15 处战斗缺口、BATTLEWORN_DUMMY 事件和宝箱房；这些是当时排查样本，不能作全库最新统计。新版增加了开箱、领取、跳过及继续的确认钩子。历史缺口保留，可在有同类新记录时分别核对；一般商店 UI 验收不等于特殊机制全部实测 |

## 八、复现与日常操作（PowerShell）

```powershell
$w = 'C:\Users\lenovo\Desktop\Slay the Spire 2'
Set-Location (Join-Path $w 'SpireReview')
$py = 'D:\Programs\Python\Python310\python.exe'
& $py -m unittest discover -s Tests -p 'test_*.py'
.\build.ps1
```

build.ps1 会用游戏程序集生成仅供编译的引用，运行补丁与时间线验证，产出 dist 目录，并将当前 PowerShell 解析到的 python 写入 history-local.json。可用 Get-Command python 核对。关闭游戏后将整个 dist/SpireReviewRecorder 复制到游戏的 mods 目录。移动 Python、权重或本项目后检查安装目录中 history-local.json 的 python、resolver、models。记录 Mod 和分析器分别发布，平时直接使用目录；用户未要求时无需打 zip。

以下示例读取已知样本，将重分析结果写到临时目录。带 --model 的命令会登记新的默认报告关联；只想验证采集时使用不带模型的命令。需要保留恢复版为默认时，请勿直接对该短局运行会登记关联的 CLI 推理。

```powershell
$s = "$env:APPDATA\SlayTheSpire2\steam\76561198981666837\modded"
$j = (Get-ChildItem "$s\profile3\spire-review\1796512047-*.review.jsonl").FullName
& $py Analyzer/timeline.py $j
& $py Analyzer/review.py $j --output "$env:TEMP\spire-review-validation.json"
# 查找游戏会打开的报告（没有匹配时将运行模型）
& $py Analyzer/history_reports.py $j "$w\pts\v22"
# 对其他选定对局推理时，按角色更换 journal、模型及输出路径
# & $py Analyzer/review.py $otherJournal --model $matchingModel --output $outputReport
```

升级前先核对 Release、commit history、协议、词表/目录、相关模型网络与 UXGuard 的差异；保存来源 SHA 和本地适配清单。依次检查公开帧/动作对应、固定样本、真实权重、游戏内显示。出现推荐变化时，先在同一帧、同一上下文、同一权重下比较合法动作与实际行，再查策略分数和 guard。禁止把复盘缺数据误解释成模型认为玩家选错。

## 九、后续交接顺序

1. **商店覆盖与事件房。** 用上表七家部分结果选回归样例，区分确定性效果、额外观察与真正需要随机状态的补货。事件房希望重现当时文本、全部选项、选牌上下文与实际结果。根据玩家体验逐场景完善。
2. **战斗比较质量。** 保持执行起点口径。先研究哪些同回合动作顺序确实等价，再减少假分歧。目标、能量、抽牌、触发器、药水和嵌套选牌均可能改变后续局面；仅凭最终血量相同不足以合并。
3. **原生结算与节点复盘。** 先验证能从选定起点按玩家原序重放并通过校验，再探索全场交给模型、从任意决策切入和送货员分歧后的补货。模拟器内部状态与模型能看到的当时公开信息要分开。当前不提供动作导致的胜率损失估计。
4. **低优先级体验。** 地图原生美术进一步贴近、其他局外场景与不同角色的实局覆盖。已有界面和阶段导航通过用户实测；接手可直接用上述旧局复查展示，只有新增记录钩子才需要有针对性的新局。

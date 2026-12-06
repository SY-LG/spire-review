# SpireReview · v0.114.0

## 游戏内历史复盘 · 记录器 0.9.0

游戏内复盘显示逐层胜率估计。曲线使用每层最后一次离层选路时的模型估值；点击楼层可跳到该层第一个步骤。缺少估值处断线，末层的实际结局单独标注。

战斗中使用药水会在验证实际目标后、移除药水前采集。能力药水等效果产生的三选一保存全部候选、实际索引和独立的模型推荐。

手动出牌在游戏确认牌和目标合法、即将扣费时采集一次公开观察。输入、执行帧与最终结果沿用同一个动作编号。嵌套选牌单独记录，恢复执行沿用原动作。分析器按帧的采集时机展示局面，旧日志继续使用当时记录的视图。

在单人历史战绩右下角、分享左侧点击“赛后复盘”。默认用本机 pts/v22 下与角色对应的权重。按对局标识和权重 SHA-256 查找报告；未命中时，从已记录的日志启动独立的赛后分析进程，完成后自动打开。离线分析器生成自定义路径的报告时也会在日志旁登记关联。安装时完整复制 dist/SpireReviewRecorder（含本机生成的 history-local.json）；若移动项目、Python 环境或权重目录，同步修改该文件的路径。

## 宝箱房 · 记录器 0.6.2 / 分析器 0.4.2

宝箱房分别采集开箱、选择具体遗物、跳过遗物和继续。领取或跳过按游戏队列中对应动作的执行结果确认。旧日志中的宝箱房缺口继续显示为缺失。新版钩子已在 v114 程序集验证，游戏内操作仍待实测。

## 地图确认 · 记录器 0.6.1 / 分析器 0.4.1

新记录在进入地图节点时核对投票目标和实际新增的访问坐标。旧记录缺少确认事件时，分析器可用同一分段中紧邻决策的公开坐标补证。无法核对、同层多次投票、跨记录缺口或重新载入时保留未确认。

## 记录器 0.6.0 · 六角色

按角色适配 SpireNet v2.1。六角色均记录 Calc3 和 Calc6r4，静默另录 795（20 表），故障机器人另录 6939（21 表），供各自发布的权重使用。所有观察共享同一次决策扫描和动作编号。用分析器 0.4.0 或更新版读取三格式记录。

## 记录器 0.5.0

**回合倒带兼容性**：需要完整复盘时，请勿使用“皮皮倒带”的战斗内回合倒带功能（实测版本 0.26.21）。可以保留安装。该功能会重建战斗并自动重放动作，记录器暂无法将重放事件可靠关联到原回合。使用后，报告可能只包含断点之后的记录。普通读档和 F5 仍按存档检查点匹配。

每个决策只扫描一次，分别编码 Calc3 和 Calc6r4。两份观察共享动作行、候选、决策编号和最终操作。observation_format.profiles 保存有效 flags，decision_frame.observations 保存各格式的 bytes、error 和编码耗时 elapsedUs（微秒）。两份观察的 ACTIONS 表有差异时记录缺口。旧日志保留原格式。

## 记录器 0.4.0

安装包是 `dist/SpireReviewRecorder/`。退出游戏，把整个目录复制到游戏的 `mods` 目录，覆盖旧版。记录位于当前 profile 的 `spire-review/`。在工作目录下的项目内运行 `.\build.ps1` 可重新构建、验证和打包。

每局一个 `<开始时间>-<对局标识>.review.jsonl`。对局标识在同一 profile 内依据开始时间、角色及种子生成摘要。种子本身不落盘。单人标准局和单人无修改项 A10 自定义局均可记录。头部含角色、模式、进阶、自定义标志与实际修改项列表。其余单人模式维持诊断采集，模型兼容性另行验证。

操作先进入内存。游戏生成存档时锁定待提交范围，底层保存任务成功后再追加一行批次。继续游戏时丢弃上一尝试的未提交操作；整局结束时单独提交结果。战斗胜利保存早于游戏的胜利通知；已成功保存的战斗房间会在该批次留下 `combat_victory_saved`。如果后续收到 `combat_won`，它属于同一场战斗。部分写入的末行在读取时标记缺口、下次打开时修复。正常 F5 回到最近快照；恢复更早备份时以批次 parent 指回有效历史，找不到唯一快照则从 gap 起记。

在项目目录运行以下命令查看有效事件：

```powershell
python Analyzer/timeline.py '完整路径\对应对局.review.jsonl'
```

分析器也能读取 0.1.0 片段。安装新版前开始的一局，如果找不到新版检查点，第一次继续时会有前史缺口。动作编号按 (segment, action) 使用。0.3.1 在手动出牌、结束回合及战斗手牌选择窗口首次显示候选时采集公开观察。observation_format 记录本次载入的编码器、schema、有效 resetFlags 和词表/目录哈希。0.4.0 申请 Calc6r4 格式（134216475）。0.4.1 至 0.4.2 使用公开骨妹 S50 v43692 权重要求的 Calc3 格式（16775963）。decision_frame.bytes 为 Base64 SPOB 原始帧；rows 的零起始行号对应帧内 ACTIONS 表。rows 中的牌实例和目标用于核对，不能当模型输入。step 在片段内递增，autoSteps 固定为 0，完整对局的模型历史仍待实现。

inputIndex 仅关联当次输入。出牌须再核对同一动作的 play_committed，结束回合须有 player_ended_turn，手牌多选应按 choice 核对最终 choice_result 数组。手牌单选与多选均按一个窗口计一次决策。开窗帧的 inputIndex 为空，candidates 将每张候选牌实例映射到初始动作行，按 choice_result 的实例集合核对最终选择。赛后可对初始候选按模型偏好排序。decision_gap、索引为空、输入取消和上下文不连续的步骤均不能用于自动判定分歧。旧版片段仍可读取。头部 modelComparable 保持 false，直至离线模型兼容性完成验证。

如需诊断 F5 前的未提交操作，在 profile 的 `spire-review` 目录创建空文件 `diagnostics.enabled`，下一次开始或继续游戏时生效。逐次尝试写在 `diagnostics/`。默认只写正式对局。

## v114 采集点与判断

以下路径均相对 `../v114/src/Core`。

| 路径与方法 | 记录依据 |
|---|---|
| Models/CardModel.TryManualPlay；GameActions/Multiplayer/ActionQueueSynchronizer.RequestEnqueue | 选择目标后、合法性检查前保存手牌实例、血量、格挡、能量和敌人。返回 false 单独标为 input_rejected。提交与手动尝试在同一同步调用中按牌对象和目标关联。相同动作在敌方回合被暂存后重提，沿用原编号。 |
| GameActions/Multiplayer/ActionQueueSet.EnqueueWithoutSynchronizing | ActionEnqueued 早于取消检查。实际进入执行或成功返回且状态为 WaitingForExecution 才记 accepted。 |
| GameActions/GameAction.Execute、PauseForPlayerChoice、ResumeAfterGatheringPlayerChoice | 每个对象独立分配编号，保留引擎队列 ID 和事件先后。选牌恢复能改变 ID。入队通知可能同步触发执行，应允许先进入执行钩子再返回入队函数。 |
| GameActions/PlayCardAction.ExecuteAction；Models/CardModel.OnPlayWrapper | 牌离手时可能直接 return，目标失效可能 Cancel。显式手动牌进入 OnPlayWrapper 记 play_committed，随后另记执行返回或异常。只有 execution_returned 的牌需要人工核对。 |
| GameActions/EndPlayerTurnAction.ExecuteAction；Combat/CombatManager.PlayerEndedTurn | 过期回合号可能导致正常返回却无实际效果。分别保存输入和游戏接受结束回合的通知。 |
| Commands/CardSelectCmd.FromHand；GameActions/Multiplayer/PlayerChoiceSynchronizer | ReserveChoiceId 可能走自动返回；只有同步结果才能证明提交。用 (玩家, choiceId) 连接结果，数组保留多选及顺序。当前仅在可确认时保留父操作，缺少父编号须视为待核对。 |
| Nodes/Combat/NPlayerHand.UpdateSelectModeCardVisibility | 读取游戏已经应用筛选后的可见牌实例与选择数量范围，忽略 peek 状态。此事件可重复；一次刷新不代表一次选择。其他弹窗的候选项仍待接入。 |
| Combat/CombatManager.CombatBegan、CombatWon、CombatEnded；Runs/RunManager.OnEnded | 胜利有单独事件，战斗结束同时覆盖胜负；以 OnEnded 的 isVictory 记录整局结论。 |
| Saves/Managers/RunSaveManager.SaveRun(SerializableRun,bool)；Runs/RunManager.SetUpSavedSingleplayer | 在序列化入口保留活动片段和游标，成功完成写入后确认检查点。实际继续游戏时对传入存档取指纹。普通浏览存档不会生成分支。 |

游戏的 `SaveManager.SaveRun` 可以吞掉底层保存异常，所以检查点挂在底层写入任务。入房流程可在产生房间内容前保存；不要按楼层或回合猜回退点。采用游戏序列化器计算存档指纹，忽略继续游戏时单独递增的 num_reloads。日志只写摘要；完整存档、随机数和隐藏牌序不写入观测。若备份恢复、崩溃或序列化差异导致找不到唯一匹配，则在有效历史开头输出 gap。指纹、运行 ID 等元数据不得进入模型输入。

## 上游基线

主要基线为 [SpireAdvisor v1.7.3](https://github.com/YuuLuo/spire-advisor/commit/7dbeca68faed29c100c9895422b6f6b3d2c0b118)。复用文件清单与原始哈希见 vendor/UPSTREAM.sha256，适配差异见 vendor/README.md。已核对 LICENSE 中的 MIT / Copyright (c) 2026 YuuLuo；单独的 Modelib 适配器有 modelib-mod/THIRD_PARTY_NOTICES.md。不得根据最新版仓库拼装依赖。

已核对 InputLog.Match、Capture 的 SelectionCapture、FrameSource、AdvisorLoop、server/infer.py 的 AdvisorEngine/GameTrackers、server/ux_guard.py 的 UXGuard。HostSrc/SOURCES.sha256 提供 LF 规范化源码校验值。新版观测有 Calc5/6 扩展；上游测试会拒绝不匹配的帧表数。骨妹的一个已发布候选为 [SpireNet v2.1](https://github.com/YuuLuo/spirenet/releases/tag/v2.1) 中的 NECROBINDER-S50-v43692-ema.pt，兼容性须以实际权重和记录帧验证。权重由用户提供。

## 分阶段验收

1. **源码与版本**。固定上述提交，针对本机 v0.114.0 (a7b9a9c0) 构建。补丁冒烟测试在独立进程对真实 sts2.dll 装卸全部钩子。
2. **战斗与 SL**。先留一份骨妹实局做逐步对照。快速提交 A/B，核对对象编号、手牌实例和目标；让 A 触发选牌并取消排队的 B，分别核对父操作恢复、多选数组与取消；同名牌选不同目标；结束回合、打赢、死亡各核对终点。保存后提交 A、B，读档后提交 C，再次读档；只在对应分支中显示 A、B。0.1.0 已实测骨妹嵌套选牌与战斗胜利，3 次 F5 触发了 3 次加载，但旧指纹无法确定父检查点。Tests/fixtures 保留最后一次首回合的精简实测事件。0.2.0 的缓存、分支和解析器已有回归测试，仍待新版 F5 实局验收。
3. **公开观察与离线模型**。从固定提交引入编码器及只读游戏适配，记录原始帧、动作索引、目标、schema、reset_flags、词表与目录哈希。队列不稳定或场景不完整时保留操作并标缺失。在相同权重与帧序列上对齐参考引擎，按玩家实际索引更新 history/cycle/UXGuard；未知选择不得沿用 pending_recommended。不能证明上下文连续的步骤标为不可比较。分析结果另存权重 SHA-256、版本和修正元数据。
4. **战斗外**。分别验证地图、选牌奖励、其他奖励、事件、商店与火堆，从提交到接受逐项建立映射，纳入同一有效历史。
5. **展示**。本地选择已录对局，按楼层、战斗、回合展示当时局面、玩家动作与 UXGuard 最终推荐，支持筛选分歧和展开操作；概率为动作偏好，P(win) 为局面估计。只对高可信已匹配记录统计分歧。

## 离线分析器 0.2.0

用法与结果字段见 Analyzer/README.md。独立发布包由 python Tools/package_analyzer.py 生成。

## 0.4.0 战斗外采集与 0.2.0 离线复盘

地图按实际新增的访问坐标确认；普通事件按选项进入 Chosen 确认；商店、火堆、奖励以返回结果确认。卡牌奖励打开与领取分别记录。牌组窗口通过网络结果中的牌组索引，普通候选网格通过原始候选索引关联。特殊事件小游戏、部分自动推进与跨幕选项仍待适配。离线回归使用合成样例，真实房间仍待验证。独立发布包包含 Analyzer/viewer.html。

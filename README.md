# SpireReview · v0.114.0

## 当前可运行的部分

`dist/SpireReviewRecorder/` 是阶段 2 的战斗诊断包，将整个目录放进游戏的 `mods` 目录即可。进入单人对局后，每次开局或继续游戏都会在当前 profile 的 `spire-review/` 下新建一个 UTF-8 JSONL 文件。文件名是本次加载的 segment UUID。没有上游运行依赖。测试时请同时保留同一 profile 下的所有片段。构建并验证使用 PowerShell 在项目目录运行 `.\build.ps1`。可传 `-GameDir`。

离线检查某次尝试的有效历史，在项目目录运行：

```powershell
python Analyzer/timeline.py '完整路径\本次加载的片段.jsonl'
```

选择最后一次继续游戏产生的片段即可检查最终分支。每条记录包含片段、局部顺序号、楼层、片段内战斗号和回合。一次玩家操作用 (segment, action) 定位。原生历史关联键为 profile 和开始时间，原生文件名是 `<StartTime>.run`。当前格式用于观察事件，`modelComparable=false`。模型帧、完整合法动作、分析结果和网页属于后续阶段。角色路径共用，首轮实机验收用骨妹。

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

主要基线为 [SpireAdvisor v1.7.0](https://github.com/YuuLuo/spire-advisor/commit/7987115759ca4101ef9a0427f32696be8fe89615)。本次复用文件清单为空，本地修改为空。已核对 LICENSE 中的 MIT / Copyright (c) 2026 YuuLuo；单独的 Modelib 适配器有 modelib-mod/THIRD_PARTY_NOTICES.md。正式引入任何文件时按实际文件连同来源声明、许可证和哈希保存在 vendor 目录，并检查嵌入的第三方代码。不得根据最新版仓库拼装依赖。

已核对 InputLog.Match、Capture 的 SelectionCapture、FrameSource、AdvisorLoop、server/infer.py 的 AdvisorEngine/GameTrackers、server/ux_guard.py 的 UXGuard。HostSrc/SOURCES.sha256 提供 LF 规范化源码校验值。新版观测有 Calc5/6 扩展；上游测试会拒绝不匹配的帧表数。骨妹的一个已发布候选为 [SpireNet v2.1](https://github.com/YuuLuo/spirenet/releases/tag/v2.1) 中的 NECROBINDER-S50-v43692-ema.pt，兼容性须以实际权重和记录帧验证。权重由用户提供。

## 分阶段验收

1. **源码与版本**。固定上述提交，针对本机 v0.114.0 (a7b9a9c0) 构建。补丁冒烟测试在独立进程对真实 sts2.dll 装卸全部钩子。
2. **战斗与 SL**。先留一份骨妹实局做逐步对照。快速提交 A/B，核对对象编号、手牌实例和目标；让 A 触发选牌并取消排队的 B，分别核对父操作恢复、多选数组与取消；同名牌选不同目标；结束回合、打赢、死亡各核对终点。保存后提交 A、B，读档后提交 C，再次读档；只在对应分支中显示 A、B。已有合成测试覆盖双重读档、检查点延迟确认、歧义和缺失。尚无实机样本。
3. **公开观察与离线模型**。从固定提交引入编码器及只读游戏适配，记录原始帧、动作索引、目标、schema、reset_flags、词表与目录哈希。队列不稳定或场景不完整时保留操作并标缺失。在相同权重与帧序列上对齐参考引擎，按玩家实际索引更新 history/cycle/UXGuard；未知选择不得沿用 pending_recommended。不能证明上下文连续的步骤标为不可比较。分析结果另存权重 SHA-256、版本和修正元数据。
4. **战斗外**。分别验证地图、选牌奖励、其他奖励、事件、商店与火堆，从提交到接受逐项建立映射，纳入同一有效历史。
5. **展示**。本地选择已录对局，按楼层、战斗、回合展示当时局面、玩家动作与 UXGuard 最终推荐，支持筛选分歧和展开操作；概率为动作偏好，P(win) 为局面估计。只对高可信已匹配记录统计分歧。

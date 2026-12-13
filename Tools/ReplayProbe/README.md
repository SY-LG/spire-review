# v0.115.0 无头引擎回放与模型接管探针

在 SpireReview 目录运行，Python 仅使用标准库。需要 v0.115.0 的 Windows 游戏文件和 .NET 9 SDK。该插件同时支撑 `Analyzer/replay_daemon.py` 的无头战斗模型接管、整局深度回合分歧分析，以及商店/火堆/战后奖励独立推演（详见 `ModelTakeover.cs`）。

```powershell
$replays = "..\SpireReview-local-replays"
python Tools/ReplayProbe/run_probe.py "$replays\profile3-71TR132VTRFZ-e573b8cf71f4.mcr" --fixture "$replays\profile3-floor33-native-check.json" --game "D:\Programs\Steam\steamapps\common\Slay the Spire 2" --dotnet "..\tools\dotnet\dotnet.exe"
```

脚本构建测试驱动，在临时目录复制游戏和驱动，以独立存档启动无窗口回放，结束后清理副本。需要约 2 GB 临时空间。可用 `--log 新文件路径` 保留诊断日志。原生校验失败时日志可能包含战斗隐藏信息，仅用于开发排查。

原生加载器负责初始化房间、随机数和校验器。驱动按录像顺序发送游戏动作、钩子、选择结果和恢复事件。在结束回合后，下一批玩家出牌阶段动作要等到玩家回合编号和可操作阶段均匹配才入队。

验收要求收到战斗结束事件、投递完最后一个录像事件，并生成录像所含的全部连续校验编号，通过原生校验。提供样例文件时还会检查录像 SHA-256，以及实际开始执行的牌实例、目标和结束回合次序。选牌后恢复执行的同一动作只计一次。输出 `final_hp` 为战斗结束时玩家生命值。

## 扣费前公开帧

在上述命令后加上 `--frames 新文件.jsonl` 即可保留每次手动出牌扣费前的 Calc6r4 公开帧、可读局面、合法动作表和匹配行。该开关仅用于隔离回放。需要的词表来自项目内固定版本。解析和权重兼容性回归使用分析器的 Python 环境，例如在 SpireReview 目录执行：

```powershell
python Tools/ReplayProbe/verify_frames.py "$replays/profile3-71TR132VTRFZ-e573b8cf71f4.execution.jsonl" reviews-v22/profile3-1796415511-NECROBINDER.json --floor 33 --model "../pts/v22/NECROBINDER-s50r4-h12-v107696-ema.pt"
```

校验按执行次序比较同场出牌，并汇总公开局面与合法动作的差异。适用于原报告具有完整出牌序列的样例。

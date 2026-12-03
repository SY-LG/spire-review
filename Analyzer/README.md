# SpireReview 离线复盘分析器 0.2.0

在解压目录（或 SpireReview 项目根目录）打开 PowerShell，以已安装 NumPy 和 PyTorch 的 Python 运行。参考依赖在 vendor/spire-advisor/server/requirements.txt。已用 Python 3.10、NumPy 1.26 和 CPU 推理验证。使用作者发布的本地骨妹权重。

    python Analyzer/review.py '对局.review.jsonl'
    python Analyzer/review.py '对局.review.jsonl' --model 'D:/models/骨妹权重.pt'

第一条仅检查帧和已确认操作。第二条离线运行 SpireNet 和 UXGuard v6。默认输出在日志旁，以 validation 或权重 SHA-256 区分，也可用 --output 指定文件。源日志可重复分析。支持已完成的骨妹单人标准战斗和无修改项 A10 自定义标准模式。旧记录若无公开观察帧，可用 Analyzer/timeline.py 查看已有事件。

结果按有效存档分支排列。actual 是游戏确认的操作，recommendedRow 是 UXGuard 最终选择，ranking 中的 probability 是该局面下的动作偏好，estimatedPwin 是模型对局面的胜率估计。actual.rows 和 recommendedRow 都是本步 rows 的零起始索引。多选作为一组展示最终实例和初始候选优先级 candidatePriority，不对整组计算一致率。

0.4.0 记录的路线、事件选项、牌组选牌、商店购买、火堆选项、奖励领取与选卡可以串入同一片段的公开历史。0.3.x 战斗记录仍按战斗分段。战斗外步骤等到后续战斗结束或整局结束才开放分析。特殊界面没有捕获的决策仍可能导致上下文不完整。下一帧传入已确认的上一动作；跨片段、缺帧、操作对应不清、多选结束或循环限制导致历史失效时，context 标出重新开始。结果中的分歧供逐步比较。unavailable 的 reason 说明格式、权重或帧错误，combat_unfinished 保留未完成战斗。流程不会补造旧记录的字段。

## 本地复盘网页

双击 Analyzer/viewer.html，点击“打开分析结果”，选上面命令输出的 JSON。可同时选择多局，按楼层、战斗、回合或已确认分歧筛选。展开操作过程查看提交和结算事件。有帧但尚无权重时也可打开 validation.json。

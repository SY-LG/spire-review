# SpireReview 离线复盘分析器

运行环境需安装 NumPy 和 PyTorch（参考依赖见 `vendor/spire-advisor/server/requirements.txt`，已用 Python 3.10 + NumPy 1.26 + CPU 推理验证）。

## 命令行用法

```powershell
# 仅校验公开帧和已确认操作
python Analyzer/review.py "<对局>.review.jsonl"

# 使用本地权重运行 SpireNet + UXGuard v6 离线推理
python Analyzer/review.py "<对局>.review.jsonl" --model "..\pts\v22\NECROBINDER-s50r4-h12-v107696-ema.pt"

# 查看有效 SL 分支事件序列
python Analyzer/timeline.py "<对局>.review.jsonl"
```

默认输出路径为 `<journal_dir>/reports/<historyStartTime>-<character>-<modelSha12>.json`（无模型校验模式后缀为 `-validation.json`），也可用 `--output` 指定自定义路径。运行推理后会自动在 `<journal_dir>/reports-index/` 注册关联，供游戏内「赛后复盘」直接命中缓存。

## 报告字段与网页查看器

- `actual`：游戏确认的玩家操作；`recommendedRow`：UXGuard 修正后的模型首选（与 `actual.rows` 均为本步 `rows` 的零起始索引）。
- `ranking[].probability`：当前局面下的动作偏好概率；`estimatedPwin`：模型对当前局面的胜率估计。
- `shopBranch`：商店独立推演结果，`complete` 表示模型已离店，`partial` 保留已完成前缀与中止原因，`pending` 表示选中但当前模拟未结算的动作。
- 双击 `Analyzer/viewer.html` 可在浏览器中打开一份或多份报告 JSON（同目录 `names-zh.js` 提供简体中文名称）。
- 战斗接管、商店/火堆/战后奖励推演与批量深度回合分析统一经由 `Analyzer/combat_replay.py` 与常驻后台守护进程 `Analyzer/replay_daemon.py` 调度执行。

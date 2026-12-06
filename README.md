# SpireReview

面向《杀戮尖塔 2》（v0.114.0）的单人赛后复盘 Mod 与离线分析工具。游戏内仅记录玩家决策与公开局面，赛后通过本地 SpireNet v2.2 权重和 UXGuard v6 进行离线推理，并在游戏历史战绩界面与独立网页中展示复盘结果。

## 目录结构

- `Mod/`：C# (.NET 9 / Harmony / GodotSharp) 游戏内 Mod，包含决策采集、存档边界 SL 检查点、历史战绩页复盘 UI（逐层胜率图、整幕地图、商店复盘与分阶段导航）。
- `Analyzer/`：Python 离线分析器，包含 SL 时间线解析（`timeline.py`）、逐步推理（`review.py`）、商店分支推演（`shop_branch.py`）、报告缓存解析（`history_reports.py`）与本地网页查看器（`viewer.html`）。
- `Tests/`：v114 钩子冒烟测试（`PatchTest.csproj`）与 Python 单元测试（`test_*.py`）。
- `Tools/`：编译期游戏程序集公开化工具（`PublicReference`）、原生战斗录像回放校验工具（`ReplayProbe`）及分析器打包脚本（`package_analyzer.py`）。
- `vendor/spire-advisor/`：固定基线（`7dbeca68` / v1.7.3）的上游 SpireAdvisor 编码器与推理服务端副本，适配说明见 `vendor/README.md`。

## 本机外部路径

- **游戏与 Mod 安装目录**：`D:\Programs\Steam\steamapps\common\Slay the Spire 2\mods\SpireReview`
- **模型权重目录**：`..\pts\v22`（六角色各保留唯一 `.pt`，按 `SHA256SUMS.txt` 校验）
- **上游参考仓库**：`..\upstream\spire-advisor`（默认 v1.7.3，含 `v1.7.4-audit` 分支）、`..\upstream\spirenet`（v2.2）
- **反编译游戏源码**：`..\v114\src\Core`
- **运行时日志与报告**：`%APPDATA%\SlayTheSpire2\steam\<steamId>\modded\profile<N>\spire-review\`
  - `<startTime>-<runId>.review.jsonl`：每局原始事件日志（种子仅参与摘要计算，不落盘）
  - `reports/<startTime>-<character>-<sha12>.json`：离线生成的复盘报告
  - `reports-index/`：`(runId, modelSha256)` 到报告路径的索引缓存
  - `legacy/`：早期测试留下的旧格式日志归档

## 构建、测试与部署

在 `SpireReview/` 目录下运行：

```powershell
# 仅构建并运行全部测试（生成 dist/SpireReview）
.\build.ps1

# 构建、测试并一键部署到游戏 mods/SpireReview（自动清理旧 SpireReviewRecorder 目录）
.\build.ps1 -Deploy

# 单独运行 Python 单元测试
python -m unittest discover -s Tests -p "test_*.py" -v
```

`build.ps1` 会生成 `history-local.json`（记录本机 `python`、`history_reports.py` 和 `pts/v22` 路径）。如果移动了项目、Python 环境或权重目录，重新运行 `.\build.ps1 -Deploy` 即可更新配置。

## 离线分析与网页复盘

游戏内在单人历史战绩页右下角点击「赛后复盘」会自动查找缓存报告，未命中时启动后台 Python 进程分析。也可以手动运行 CLI：

```powershell
# 仅校验采集帧与时间线（不加载模型）
python Analyzer/review.py "<journal>.review.jsonl"

# 使用指定角色权重进行离线推理（默认输出到同级 reports/ 目录）
python Analyzer/review.py "<journal>.review.jsonl" --model "..\pts\v22\NECROBINDER-s50r4-h12-v107696-ema.pt"

# 查看有效 SL 分支时间线
python Analyzer/timeline.py "<journal>.review.jsonl"
```

双击 `Analyzer/viewer.html` 可打开任意已生成的报告 JSON（支持同时加载多局、按楼层/战斗/回合/分歧筛选）。

## 已知边界与后续方向

- **商店覆盖与事件房**：部分特殊药水、遗物获得效果以及送货员分歧后的随机补货会在商店独立推演中保留已完成前缀并标记中止原因；事件房的文本、全部选项与选牌上下文展示待补全。
- **战斗比较质量**：当前以 `CardModel.SpendResources` 扣费前为执行起点；后续可研究同回合等价操作顺序以减少假分歧。
- **整场战斗重打与节点接管**：基于 `Tools/ReplayProbe` 的原生结算校验，逐步探索从指定节点交由模型接管推演。
- **回合倒带兼容性**：皮皮倒带的战斗内回合回退会重建并重放战斗，可能导致该断点前的事件无法可靠关联；普通 F5 快速 SL 走原生存档检查点，正常支持。

# SpireAdvisor 来源
固定提交 [e4e55d5c72b6e3ef425ffd2249d6d971ad799e6a](https://github.com/YuuLuo/spire-advisor/tree/e4e55d5c72b6e3ef425ffd2249d6d971ad799e6a)（v1.9.0，含 STS2 v0.115.0 适配与 Calc6r5/Calc6r6 编码器及模型支持）。UPSTREAM.sha256 按上游原始字节列出复用文件，路径相对 spire-advisor/。HostSrc 自带上游源文件的 LF 校验清单。发行包包含 MIT 许可和版权声明。上游 Modelib 目录的独立第三方组件未引入。

DrawKnowledgeTracker.cs 有两处适配：Harmony owner 使用专用 ID（`sylg.spirereview.drawknowledge`），当前 RunContext 从 Mod 的 Scanner 获取。Mod/EncoderBridge.cs 中的 FindAll 和 Rec 摘自同一提交 mod/src/Game/Assist.cs，其余适配在 Mod/。原始 Assist.cs SHA-256 为 5240cab09bb020579bb20f5dc176bbaba1a47fe5cdc530d73e8704b7cfd04aea。只调用只读扫描、捕获和编码入口。游戏程序集仅作编译引用，由 Tools/PublicReference 在 obj 内生成可访问内部成员的本地副本。

0.3.1 在 Capture.cs 暴露当前异步调用的选牌上下文，并为 Scanner.Scan 增加可选的开窗上下文参数，使 UI 在外层 Task 返回前显示时也能编码初始候选。

离线分析器原样复用同一提交的 server/infer.py、server/ux_guard.py、server/spire、requirements.txt 和配套的 removal-ratings 与 fair-localization-eng。清单列出每个文件的原始哈希。记录 Mod 独立构建。

0.4.0 的 Scanner 在记录显式开窗事件时允许获取初始三选一帧；常规扫描仍保留上游的动画等待判断。
通用牌组选牌用游戏已筛选和排序的开窗候选初始化 CardSelectBuilder，避免再次调用筛选回调。

Rooms.cs 将战斗动作枚举主体提取为 EnumerateState，供回放在手动出牌扣费前复用。常规扫描仍检查引擎和座位就绪状态。

0.8.1 在 Rooms.cs 枚举战斗药水时允许纳入当前正在消耗的药水，供移除前采集使用。

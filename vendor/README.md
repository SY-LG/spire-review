# SpireAdvisor 来源
固定提交 [7987115759ca4101ef9a0427f32696be8fe89615](https://github.com/YuuLuo/spire-advisor/tree/7987115759ca4101ef9a0427f32696be8fe89615)。UPSTREAM.sha256 按上游原始字节列出复用文件，路径相对 spire-advisor/。HostSrc 自带上游源文件的 LF 校验清单。发行包包含 MIT 许可和版权声明。上游 Modelib 目录的独立第三方组件未引入。

DrawKnowledgeTracker.cs 有两处适配：Harmony owner 使用记录器专用 ID，当前 RunContext 从记录器的 Scanner 获取。Recorder/EncoderBridge.cs 中的 FindAll 和 Rec 摘自同一提交 mod/src/Game/Assist.cs，其余适配在 Recorder/。原始 Assist.cs SHA-256 为 5240cab09bb020579bb20f5dc176bbaba1a47fe5cdc530d73e8704b7cfd04aea。只调用只读扫描、捕获和编码入口。游戏程序集仅作编译引用，由 Tools/PublicReference 在 obj 内生成可访问内部成员的本地副本。

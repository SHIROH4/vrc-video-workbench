# 开发步骤（Step Plan）

首发范围：Windows x64、C#/.NET、Avalonia、用户自带腾讯云 COS 凭据、首次运行下载媒体工具。

## Step 0 — 仓库基线

- 建 solution、项目骨架、`global.json`、中央包版本、`.editorconfig`、Nullable 和 analyzers。
- 添加 README、架构文档、许可证决策占位、贡献指南、安全政策、Issue/PR 模板。
- Actions 配置 Windows 构建、格式检查、静态分析、单测；`main` 分支保护，功能通过短期分支与 PR 合并。
- 验收：干净 runner 可重复 restore/build/test；无秘密进入 Git。

## Step 1 — Domain / Application

- 定义 MediaSource、MediaAsset、TranscodeProfile、UploadTarget、UploadJob 和状态不变量。
- 实现状态机、队列抽象、进度事件、取消与重试语义。
- 用 fake resolver、processor、storage 覆盖成功、失败、取消、重试和非法迁移。

## Step 2 — 持久化与凭据

- SQLite 版本化迁移；保存任务、非秘密偏好和缓存索引。
- 实现 Windows Credential Manager 的 `ICredentialStore`。
- 定义重启恢复和下载/转码临时文件生命周期；密钥不得写 SQLite。

## Step 3 — Avalonia 工作台

- 建导航、白色简约主题、上传输入区、队列列表、任务详情、媒体库和设置页。
- 接入文件选择/拖放和粘贴 URL；ViewModel 不引用 COS/FFmpeg SDK。
- 验收键盘可用、缩放可读、长任务不阻塞 UI。

## Step 4 — 首次获取工具与进程宿主

- [x] 工具清单记录名称、版本、下载源、SHA-256、许可证与 Windows x64 架构；从 yt-dlp 与 FFmpeg-Builds 官方 GitHub Release 元数据读取当前发行版，校验文件名和 HTTPS 下载源，并使用 Release digest 或上游 checksum 文件。FFmpeg 选择 GPL 构建，以提供规划中的 x264 编码器。
- [x] 设置页提供工具状态、版本刷新和手动安装/更新；下载前展示用途、许可证、来源、SHA-256，并要求用户明确同意。
- [x] 校验通过后原子安装至 `%LOCALAPPDATA%/VrcVideoWorkbench/tools`；版本目录分离、活动版本指针原子替换，更新失败恢复旧版。
- [x] 统一进程宿主：`ArgumentList`、最小继承环境变量、异步有界读取 stdout/stderr、进程树取消、超时、退出码和 URL 查询参数脱敏。
- [x] 单测覆盖许可拒绝、哈希不匹配、ZIP 路径穿越、安装记录校验、进程超时与输出脱敏。
- 完成记录：[`step-4-completion.md`](step-4-completion.md)。

## Step 5 — 本地视频探测和转码

- [x] FFprobe JSON 读取容器、编码、分辨率、帧率、时长、像素格式与所有音视频流；按 MP4/H.264/AAC（允许无音轨）和 yuv420p 判断兼容性。
- [x] 默认转码 MP4/H.264/AAC、yuv420p、faststart、CRF 20、medium；兼容输入直接使用原文件。
- [x] 解析 FFmpeg 实时进度，支持进程树取消、临时输出清理和同目录原子发布；源文件不会被覆盖。
- [x] 设置最多 2 个并行探测、1 个转码；本地文件加入任务后自动探测，需要时排队转码，详情显示媒体信息、进度和处理结果路径。
- [x] 模拟测试覆盖格式解析、跳过转码、进度、取消和失败清理；真实集成测试覆盖 AVI/MPEG-4+MP3、MP4/H.264+AAC、无音轨 WebM/VP9、60 秒可变帧率视频及源文件哈希不变。
- 完成记录：[`step-5-completion.md`](step-5-completion.md)。

## Step 6 — 在线解析与下载

- [x] 实现 `YtDlpMediaResolver`：校验 HTTP(S) 链接并拒绝 localhost/内网 IP 字面量，提取标题/时长/分辨率/可用画质，支持 720p、1080p 与来源最高。
- [x] 通过受控参数调用 yt-dlp JSON 与 progress-template 接口；忽略用户配置、不读浏览器 Cookie、不调用遥测，合并音视频时显式指定应用安装的 FFmpeg。
- [x] 下载并发默认 2，支持设置 1–4 并即时生效；用户画质偏好及并发数原子保存到本机配置。
- [x] 每个下载任务使用独立目录；支持实时进度、取消/重试及临时文件清理。错误映射为登录、地区、格式、限流、网络、视频失效和平台变化等可行动提示。
- [x] 单测覆盖 JSON 预览、格式选择、进度、错误映射、内网 URL 拒绝、偏好持久化和动态并发。
- 完成记录：[`step-6-completion.md`](step-6-completion.md)。

## Step 7 — COS 上传和管理

- [x] BYOK 设置表单：SecretId/SecretKey 写 Windows Credential Manager，可替换或删除；Bucket/Region/对象前缀和签名链接有效期写普通设置文件。
- [x] 在独立 Storage 实现中接入腾讯云 COS .NET SDK：校验桶连通性、自动分片上传和进度、限流/服务端错误有限重试、对象列表、私有对象限时签名链接及前缀内删除。
- [x] 应用任务可上传已下载/处理视频，任务详情展示对象键、分享 URL 和到期时间；媒体库支持刷新、生成链接和确认删除。
- [x] 校验 bucket / region / object key，链接仅接受 HTTPS；任务错误和状态文案不泄露 SDK 原始异常或凭据。
- [x] 单测用 fake COS client 覆盖凭据传递、上传/进度、连接、列表、签名链接、删除、重试和前缀隔离。
- 完成记录：[`step-7-completion.md`](step-7-completion.md)。实桶 smoke test 需要用户在设置页输入自己的 BYOK 凭据和 bucket。

## Step 8 — 端到端可靠性

- [x] 串联在线下载、媒体探测/转码与手动 COS 上传；结果可复制/打开，转码并发 1 个。
- [x] SQLite 保存任务历史、处理阶段和结果；应用重启后恢复记录并将活动任务标为可重试；上传中断优先复用已下载输出。
- [x] 支持取消、阶段性重试、清理已完成任务记录和安全清理 `.part` / `.tmp` / `.partial` 临时文件；活动任务期间禁用清理。
- [x] 默认最多 2 个网络任务，下载、COS 上传及桶访问操作共享动态并发限制；桌面任务列表限制 200 项，队列核心保留 32 项有界背压。
- [x] 当前 Windows 用户通过 DPAPI 加密 SQLite 中的视频来源与 COS 预签名链接；源文件和可用视频结果不会被临时缓存清理删除。
- [x] 测试任务持久化/加密、重启恢复状态、取消、有界队列、临时文件隔离、网络限流重试和真实 FFmpeg 转码场景。
- 完成记录：[`step-8-completion.md`](step-8-completion.md)。磁盘满和真实 COS 限流未对生产资源注入故障；通过 IO 错误路径与 mock 限流覆盖对应行为。

## Step 9 — Windows 打包与安全审查

- [x] self-contained `win-x64` 发布，提供 Inno Setup 当前用户安装器和 portable ZIP；关闭 trimming，避免 Avalonia 反射/原生依赖被裁剪。
- [x] 发布生成 SHA-256 清单、CycloneDX SBOM、NuGet 第三方许可文本、变更日志和签名状态；检查发布目录不包含用户 COS 密钥。
- [x] 支持通过 `WINDOWS_SIGNING_CERT_PFX_BASE64` 与 `WINDOWS_SIGNING_CERT_PASSWORD` Secrets 为应用和安装器签名；未配置时明确标注 unsigned。ZIP 内应用可执行文件仍保持签名。
- [x] 包含包内/解压后启动 smoke test，以及安装、同版本重装、卸载和用户数据保留检查；安装目录是 per-user，卸载保留 `%LOCALAPPDATA%/VrcVideoWorkbench`。
- [ ] 真实跨版本升级与旧版本回滚需有至少两个可用版本包；本步骤验证同版本重装和数据保留，旧版本安装器可用于回滚，跨版本场景待 preview 发布时补测。
- [ ] 未安装 FFmpeg/yt-dlp 的首次在线任务以及工具哈希/许可拒绝流程已有 Step 4 覆盖；本步骤不重复对生产站点执行下载测试。
- 发布 workflow 仅上传 Actions artifacts，不自动创建公开 Release：仓库开源许可证仍未决定，签名证书也尚未配置。
- 完成记录：[`step-9-completion.md`](step-9-completion.md)。

## Step 10 — Preview 与 Stable

- 发布 preview channel，按 Issue 分类收集用户主动提供的脱敏诊断。
- 解决崩溃、数据丢失、安全和安装阻断问题后冻结功能并发布稳定版。
- 发布页提供支持范围、已知限制、工具版本和升级/卸载说明。

## 分支与版本

- `main` 保持可构建；`feat/<topic>`、`fix/<topic>` 经 PR 合并，CI 必须通过。
- 使用 SemVer，预览版本 `-preview.N`；`vX.Y.Z` tag 驱动 release。
- 架构决定新增 `docs/adr/NNNN-title.md`，禁止无记录地改变接口边界。

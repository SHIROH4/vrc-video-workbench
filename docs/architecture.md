# VRC Video Workbench — 项目架构与技术决策

**状态：** Draft / 首发范围已确认  
**日期：** 2026-12-05  
**仓库：** [SHIROH4/vrc-video-workbench](https://github.com/SHIROH4/vrc-video-workbench)

## 1. 产品目标与首发范围

Windows 桌面应用，完成“本地视频或在线视频页面 → 下载/探测 → 必要时转码 → 腾讯云 COS 上传 → 生成 VRChat 可用链接”的工作流，并提供任务历史与对象管理。

首发只支持 Windows x64。后续是否支持 macOS/Linux，在 Windows 版本稳定后评估。应用不提供服务端代理；不尝试绕过 DRM、付费、登录或平台访问控制，只处理用户有权访问和保存的内容。

## 2. 技术栈决策（ADR-001）

- **C# / .NET 10 LTS**：应用语言与运行时，锁定 SDK、依赖版本。
- **Avalonia UI + MVVM**：简洁桌面工作台，界面状态与业务任务分离。
- **Microsoft.Extensions.Hosting / DI / Options / Logging**：宿主、依赖注入、配置和日志。
- **SQLite**：任务历史、偏好、媒体元信息和远端列表缓存。
- **yt-dlp**：受控子进程，用于 Bilibili、抖音等页面解析和下载；版本固定、可诊断、可更新。
- **FFmpeg / FFprobe**：媒体探测和转码，通过受控子进程执行。
- **腾讯云 COS .NET SDK**：首发唯一对象存储实现；由存储接口隔离。
- **xUnit + GitHub Actions**：自动化测试和 Windows 发布流水线。

应用的主要工程难点是桌面工作流编排：子进程管理、异步任务、取消与状态呈现、流式网络上传和可靠打包。C#/.NET 与 Avalonia 适合这些需求。媒体编解码性能由 FFmpeg 决定，语言选择主要影响维护、错误处理和发布体验。

## 3. Windows 点击即用分发

首发提供签名 Windows x64 安装包，附便携 ZIP。采用 .NET self-contained 发布，不要求用户预装 .NET、FFmpeg 或 yt-dlp。首次启动时，在用户同意工具用途和许可证后，从可信发布源下载锁定版本的 FFmpeg/FFprobe 与 yt-dlp，校验 SHA-256（上游支持则同时验证签名），安装到应用数据目录并记录版本。后续可在设置页检查和更新；新版本校验完成后原子替换，失败回滚。应用更新和媒体工具更新分开管理。

首次下载第三方工具应展示用途、版本、许可证及来源。发布前审查 FFmpeg 构建选项与许可证、yt-dlp 许可证及 COS SDK 许可证；随包提供第三方声明和 SBOM。禁止从任意网页镜像静默下载可执行文件。

GitHub Actions 在 Windows runner 构建、测试并生成安装包与校验和。发布 tag 后产出 draft release，审阅后发布。签名证书仅放受保护的 CI secrets；更新元数据应签名或采用等效完整性校验。

## 4. 整体架构

```text
┌───────────────────────────────────────────────────┐
│ Presentation: Avalonia Views + MVVM ViewModels     │
│ 导航、表单、任务列表、进度、错误和可访问性           │
└──────────────────────┬────────────────────────────┘
                       │ 用例调用 / 状态观察
┌──────────────────────▼────────────────────────────┐
│ Application: Use Cases + Job Orchestrator          │
│ 验证、队列、并发限制、取消、重试、持久化             │
└─────────┬────────────┬──────────────┬─────────────┘
          │            │              │
┌─────────▼──────┐ ┌───▼──────────┐ ┌─▼────────────────┐
│ Domain         │ │ Media Adapter│ │ Storage Adapter   │
│ Job/Asset/Link │ │ yt-dlp/FFmpeg│ │ Tencent COS SDK   │
└────────────────┘ └──────────────┘ └──────────────────┘
          └───────────────┬──────────────┘
                ┌─────────▼─────────┐
                │ Infrastructure   │
                │ SQLite / Windows  │
                │ Credential / Logs │
                └───────────────────┘
```

建议仓库结构：

```text
src/
  VrcWorkbench.App/                      # Avalonia 启动、视图、导航、ViewModel
  VrcWorkbench.Application/              # 用例、队列、接口、DTO、验证
  VrcWorkbench.Domain/                   # 任务、媒体、存储对象及状态规则
  VrcWorkbench.Infrastructure/           # SQLite、Windows 凭据库、日志、文件系统
  VrcWorkbench.Media/                    # yt-dlp / FFmpeg / FFprobe 适配器
  VrcWorkbench.Storage.Abstractions/      # 存储契约
  VrcWorkbench.Storage.TencentCos/        # COS 实现
tests/
  VrcWorkbench.Domain.Tests/
  VrcWorkbench.Application.Tests/
  VrcWorkbench.Media.Tests/
  VrcWorkbench.Storage.Tests/
docs/
  architecture.md
  development-steps.md
  adr/
```

依赖方向为 App → Application → Domain；Infrastructure、Media、Storage 实现 Application 定义的接口。Domain 不依赖 UI、SQLite、COS SDK 或外部媒体工具。凭据抽象为 `ICredentialStore`，首发实现 Windows Credential Manager。

关键契约表达领域能力，不镜像第三方 SDK：

```csharp
public interface IMediaResolver
{
    Task<ResolvedMedia> ResolveAsync(MediaSource source, ResolveOptions options,
        IProgress<MediaProgress>? progress, CancellationToken cancellationToken);
}

public interface IMediaProcessor
{
    Task<MediaProbe> ProbeAsync(string path, CancellationToken cancellationToken);
    Task<ProcessedMedia> ProcessAsync(string path, TranscodeProfile profile,
        IProgress<MediaProgress>? progress, CancellationToken cancellationToken);
}

public interface IObjectStorageProvider
{
    Task<UploadReceipt> UploadAsync(Stream content, ObjectKey key, UploadOptions options,
        IProgress<TransferProgress>? progress, CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredObject>> ListAsync(ListOptions options, CancellationToken cancellationToken);
    Task DeleteAsync(ObjectKey key, CancellationToken cancellationToken);
}
```

所有 I/O 支持取消。子进程通过 `ProcessStartInfo.ArgumentList` 传参，禁止 shell 字符串拼接。上传按流/分块执行，不把整个大文件读入内存。

## 5. 媒体策略默认值

这些是首发建议默认值，用户可在设置中更改；普通设置保持简单，高级参数折叠显示。

### 下载画质

默认选择**最高不超过 1080p 的可用画质**，优先合并最佳视频和音频流，容器优先 MP4；不为最后缩小而自动下载 4K。低于 1080p 时取来源最高质量。解析确认页显示实际分辨率、格式和预估大小。用户可选择 720p、1080p 或来源最高。理由是适应 VRChat 屏幕观看，同时控制下载时间、文件体积和 COS 流量。

### 转码

目标为 MP4 / H.264 (`libx264`) + AAC、`yuv420p`、`+faststart`；默认 CRF 20、preset `medium`、AAC 192 kbit/s，保留源分辨率与帧率，不做放大。输入已为目标播放器兼容的 H.264/AAC + MP4 时跳过转码。额外提供“更快”（`veryfast`、CRF 22）与“更小”（`slow`、CRF 20）预设。硬件编码仅作用户选择的可选项，失败回退软件编码。正式冻结参数前，使用典型视频样本比较质量、文件体积和耗时。

### 并发

默认最多 **1 个转码任务 + 2 个网络任务**（下载/上传）；网络并发范围 1–4，转码并发范围 1–2。避免首次默认同时转码造成 CPU、磁盘和温度负载。上传/下载限流或临时网络错误使用有上限的指数退避与抖动。任务前检查磁盘空间，临时文件放在应用缓存目录并提供清理入口。

## 6. COS 凭据、安全与隐私

首发为用户自带凭据（BYOK）：SecretId、SecretKey、Bucket、Region。密钥存 Windows Credential Manager，普通配置仅保存非秘密字段。设置页提供权限/连通性验证。指导用户创建专用子账号和最小权限策略，限制桶、路径和必要操作，避免使用主账号密钥。链接有效期可配置，提示持有签名链接者可在期限内访问。

不得将密钥、Cookie、完整签名 URL 写入仓库、日志、崩溃报告或数据库。URL 限 HTTP(S) 及允许平台，限制重定向目标，拒绝本地文件协议、localhost 和私有网段。文件名规范化，输出限制在任务目录。诊断包用户主动导出并自动脱敏。

## 7. 任务状态与恢复

任务状态：`Queued → Resolving → Downloading → Probing → Transcoding? → Uploading → Completed`，以及 `CancelRequested`、`Canceled`、`Failed`、`NeedsAttention`。Application 层统一验证状态转移并写入 SQLite。重启后保留完成历史；中断任务标记为可重试或需确认，不假设外部进程能续传。源文件、下载缓存和转码临时文件分开管理。

## 8. 质量门槛

- Nullable Reference Types、`.editorconfig`、Roslyn analyzers；PR 执行格式、静态分析、构建和单测。
- 测试覆盖状态机、队列、取消、重试、重启恢复；不使用真实云密钥。
- 验证磁盘不足、大文件、非零子进程退出、断网、COS 限流、凭据错误。
- 发布审查许可证、漏洞、SBOM、安装/卸载/升级/回滚和干净 Windows 首次启动。
- 日志脱敏；键盘导航、可访问名称、缩放和高对比度基本可用。

## 9. 待 ADR 决策

- 最终应用名称和许可证（MIT 或 Apache-2.0，先审查再分发工具后选择）。
- COS 权限策略文档和签名链接默认期限。
- yt-dlp/FFmpeg 锁定版本、可信下载渠道及许可证文本呈现。
- 通过样本测试确认编码预设、默认并发和硬件加速支持。

# Step 4 完成记录：媒体工具与受控进程

## 本步交付

- `MediaToolReleaseCatalog` 只接受已配置的 yt-dlp 与 FFmpeg-Builds Release；从 GitHub Release API 获取版本和资产，优先使用资产 SHA-256 digest，缺少 digest 时读取该 Release 的 checksum 文件。FFmpeg 采用 GPL 构建，以包含后续 H.264 转码预设所需的 x264 编码器。
- 设置页展示本机工具版本和校验状态，并提供手动安装/更新入口。首次安装或版本变更时先展示用途、许可名称、许可文本链接、官方下载链接和 SHA-256；用户选择“同意并下载”后才发起下载。
- `MediaToolInstaller` 将包限制为 350 MiB，限制 ZIP 展开总量为 800 MiB 和最多 20,000 个条目。解压拒绝路径穿越和符号链接，安装前校验 SHA-256。每个版本独立安装，使用临时目录和原子 `current.json` 指针切换；同版本替换失败时恢复旧目录。
- `ExternalProcessRunner` 使用 `ProcessStartInfo.ArgumentList`，不经过 shell；默认仅继承常用 Windows 系统/用户路径环境变量，stdout/stderr 异步有界读取，超时或取消时终止整个进程树，错误输出中的 HTTP(S) 查询串会被脱敏。
- 工具安装位置：`%LOCALAPPDATA%\VrcVideoWorkbench\tools`。当前安装版本启动时会重新计算可执行文件 SHA-256。

## 主要实现

- `src/VrcWorkbench.Infrastructure/MediaTools/MediaToolManifest.cs`
- `src/VrcWorkbench.Infrastructure/MediaTools/MediaToolReleaseCatalog.cs`
- `src/VrcWorkbench.Infrastructure/MediaTools/MediaToolInstaller.cs`
- `src/VrcWorkbench.Infrastructure/MediaTools/ExternalProcessRunner.cs`
- `src/VrcWorkbench.App/ViewModels.cs`、`MainWindow.axaml`、`MainWindow.axaml.cs`

## 验收结果

- Release 构建：通过，0 warning、0 error。
- 自动化测试：17 项通过（Domain 7、Application 2、Infrastructure 8），包括新增安装器和进程宿主测试。
- 完整实时下载未在开发验证中触发；安装器通过本地模拟 HTTP 响应验证。应用首次实际安装时仍需联网并由用户在许可窗口确认。

## 用户首次使用

本步没有需要现在手工配置的操作。需要安装或更新工具时，打开“设置” → 对应工具选择“安装 / 检查更新” → 检查所显示的版本、许可和官方下载来源 → 选择“同意并下载”。下载期间可以取消；拒绝许可不会下载文件。

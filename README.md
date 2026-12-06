# VRC Video Workbench

面向 VRChat 视频工作流的 Windows 桌面应用，支持本地或在线视频来源解析、媒体处理和腾讯云 COS 上传。

## 项目状态

当前项目已具备 Windows 桌面端的在线解析/下载、本地探测与转码、腾讯云 COS 上传、任务历史与重试功能；开发状态和发布步骤见开发计划。

## 技术文档

- [项目整体架构与技术决策](docs/architecture.md)
- [开发步骤 Step Plan](docs/development-steps.md)
- [贡献指南](CONTRIBUTING.md)
- [安全政策](SECURITY.md)

## 开发环境

- Windows 10/11 x64
- .NET 10 SDK（版本通过 `global.json` 固定）
- Git

```powershell
dotnet restore VrcVideoWorkbench.slnx
dotnet build VrcVideoWorkbench.slnx -c Release
dotnet test VrcVideoWorkbench.slnx -c Release
```

第三方媒体工具不会由开发依赖自动安装；应用实现阶段将通过受控工具管理流程获取。

## Windows 发布构建

Windows x64 发布包使用 self-contained .NET 部署，因此目标电脑无需预装 .NET。媒体处理工具仍由应用在首次使用时展示许可与来源并单独下载，不打进应用安装包。

```powershell
choco install innosetup --yes
./eng/Publish-Windows.ps1 -Version 0.1.0-preview.0
./eng/Test-Windows-Installer.ps1 -InstallerPath ./artifacts/windows/VrcVideoWorkbench-0.1.0-preview.0-win-x64-setup.exe
```

`Publish-Windows.ps1` 同时生成 portable ZIP、安装器、SHA-256 清单、CycloneDX SBOM 和 NuGet 许可材料。通过 GitHub Actions tag/workflow_dispatch 可构建相同制品。正式签名需配置 `WINDOWS_SIGNING_CERT_PFX_BASE64` 与 `WINDOWS_SIGNING_CERT_PASSWORD` Actions Secrets；许可证决策完成前，发布工作流只上传短期 Actions artifacts，不创建公开 Release。

## 安全提醒

不要提交云密钥、Cookie、签名链接、个人媒体或未脱敏诊断数据。仓库许可证尚待决策，当前 `LICENSE-DECISION.md` 仅说明待选状态。

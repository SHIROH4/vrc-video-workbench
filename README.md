# VRC Video Workbench

面向 VRChat 视频工作流的 Windows 桌面应用，支持本地或在线视频来源解析、媒体处理和腾讯云 COS 上传。

## 项目状态

当前处于重构早期阶段，已建立 .NET solution 和工程规范基线。功能实现按开发计划推进。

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

## 安全提醒

不要提交云密钥、Cookie、签名链接、个人媒体或未脱敏诊断数据。仓库许可证尚待决策，当前 `LICENSE-DECISION.md` 仅说明待选状态。

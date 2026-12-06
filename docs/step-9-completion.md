# Step 9 — Windows 打包与安全审查

## 已完成

- 添加 `eng/Publish-Windows.ps1`：发布 self-contained `win-x64` 应用、不启用 trimming，生成便携 ZIP 和 Inno Setup 当前用户安装器。
- 添加启动参数 `--package-smoke-test`：检查关键托管程序集、SQLite native DLL 和依赖加载；发布目录和 ZIP 解压目录均运行该检查。
- 添加 `eng/New-ThirdPartyNotices.ps1`：从实际发布 `deps.json` 收集 NuGet 依赖，产出 CycloneDX 1.5 SBOM、第三方清单并复制包内许可证文本；无法识别许可的依赖标为需人工审查。
- 添加 Inno Setup 配置：提供开始菜单快捷方式，可选桌面快捷方式；安装/卸载不清理 `%LOCALAPPDATA%/VrcVideoWorkbench` 用户数据。
- 添加 `eng/Test-Windows-Installer.ps1`：在隔离安装目录安装、同版本重装、执行应用 smoke test、卸载，并确认用户数据标记仍存在。
- 添加 `.github/workflows/release-windows.yml`：在 Windows runner 构建、格式检查、测试并上传 portable ZIP、安装器、SBOM、许可证材料和哈希；可选用仓库 Secrets 签名 apphost 与安装器。
- 发布包生成基于 Git tag 的变更日志；SHA-256 清单使用相对路径区分文件。
- 更新 README 和开发计划，明确外部媒体工具不包含在应用包中、安装器是 per-user 部署，且许可证未决时 workflow 不发布公开 Release。

## 验证边界

- 本地需有 Inno Setup 6 才能生成安装器；CI 会安装 Inno Setup 并执行安装/卸载 smoke test。
- 当前安装器测试验证同版本重装及数据保留，不声称覆盖真实跨版本升级/回滚。发布两个版本后应再对旧版安装器执行回滚验收。
- 首次下载 yt-dlp/FFmpeg 与哈希、许可拒绝流程由 Step 4 实现和测试覆盖；本步骤不对真实第三方下载源做网络集成测试。
- GitHub Actions 签名 Secrets 和仓库开源许可证尚待配置；因此这次只构建 unsigned 或由维护者签名的 artifacts，不自动创建公开 Release。
- 依赖扫描发现 Tencent.QCloud.Cos.Sdk 包未提供可识别的 NuGet 许可证元数据；SBOM 将其标记为需人工审查，公开分发前需核查该 SDK 的再分发条款。

## 本地命令

```powershell
choco install innosetup --yes
./eng/Publish-Windows.ps1 -Version 0.1.0-preview.0
./eng/Test-Windows-Installer.ps1 -InstallerPath ./artifacts/windows/VrcVideoWorkbench-0.1.0-preview.0-win-x64-setup.exe
```

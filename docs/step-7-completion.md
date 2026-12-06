# Step 7 完成记录：腾讯云 COS 上传与媒体管理

## 本步交付

- 使用腾讯云官方 .NET SDK `Tencent.QCloud.Cos.Sdk 5.4.51`，由独立 `VrcWorkbench.Storage.TencentCos` 项目封装。Application 只依赖 `IObjectStorageProvider`；UI 不引用 SDK 类型。
- 设置页支持 Bucket（bucketname-APPID）、Region、对象前缀、签名链接有效期（1、6、24、72 或 168 小时）、连接验证和密钥删除。默认前缀 `vrc-video-workbench`、链接有效期 24 小时。
- SecretId 和 SecretKey 分别使用 Windows Credential Manager Generic Credential 保存；SecretKey 输入框掩码显示。明文密钥不写 `preferences.json`，诊断和用户错误消息不显示 SDK 原始异常、请求头或密钥。
- 上传为 HTTPS，键名位于配置前缀下，并采用 `年/月/随机ID-文件名` 形式避免覆盖。SDK 高级 TransferManager 负责小文件简单上传及大文件分片；分片 8 MiB 起步、按 10,000 分片上限调整，对象键不超过 850 字节，单对象超过 50,000 GB 拒绝。
- 上传进度传到任务进度条；支持取消、服务端 429/5xx 和网络异常最多 3 次短退避重试。删除仅允许操作当前配置前缀内对象，且 UI 再次确认。
- 上传成功生成私有对象 HTTPS 预签名 GET URL，按设置的 1–168 小时过期；任务详情显示 URL 和过期时间。媒体库按前缀读取最多 100 个对象，可刷新、生成链接、删除。
- 对象操作使用最新存储 SDK 方法；COS 不会被应用设为公开读。

## 验收

- Release 构建通过，0 warning、0 error。
- 新增 fake client 测试覆盖连接验证、上传键与凭据、上传进度、对象列表、限时链接、删除、瞬态重试、权限失败不重试、凭据缺失及前缀隔离。
- 完整测试由本机 mock 执行；没有提供测试桶或云密钥，因此本次没有向真实 COS 发送请求。安装后用户可在“设置 → 腾讯云 COS”填写自己的值，保存密钥后点“验证连接”；通过后选中已处理的视频上传。

## 最小权限建议

建议使用专用 CAM 子账号，只授权一个目标 bucket 和应用前缀：桶验证 `cos:HeadBucket`，列举对象 `cos:GetBucket`，上传 `cos:PutObject`、`cos:InitiateMultipartUpload`、`cos:UploadPart`、`cos:CompleteMultipartUpload`、`cos:AbortMultipartUpload`，删除 `cos:DeleteObject`。应用只生成对象范围的 GET 预签名链接；持有链接者在有效期内可读取该对象。

腾讯云官方建议优先使用临时密钥，并按最小权限原则授权；本版本遵循既定 BYOK 方案接收用户自行创建的凭据。参考 [COS .NET SDK 上传文档](https://cloud.tencent.com/document/product/436/47231)、[COS 预签名下载说明](https://cloud.tencent.com/document/product/436/14116) 和 [腾讯云官方 .NET SDK 仓库](https://github.com/tencentyun/qcloud-sdk-dotnet)。

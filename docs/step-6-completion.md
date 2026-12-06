# Step 6 完成记录：在线视频解析与下载

## 本步交付

- `YtDlpMediaResolver` 使用 `IExternalProcessRunner` 与 `IMediaToolLocator`，保持 yt-dlp 进程适配位于 Media 层，UI 不直接处理进程参数。
- 解析使用 yt-dlp 官方 JSON 输出，显示标题、时长、分辨率和格式高度；画质选择为 720p、1080p 或来源最高。单视频请求加 `--no-playlist`，不会把播放列表展开成批量下载。
- 下载进度使用 yt-dlp `--progress-template` 输出，输出到每任务独立目录；FFmpeg 路径显式指定为应用安装版本，下载合并后保留单一视频文件。失败或取消时清除未完成任务目录。
- yt-dlp 调用带 `--ignore-config`、`--no-cache-dir`、`--no-call-home`，不从浏览器读取 Cookie；错误信息映射为登录、地区限制、画质、平台、限流、视频失效或网络建议，不展示进程原始错误或带查询参数的 URL。
- 在线任务自动解析并下载，支持取消和重试。设置默认 1080p、最大并发 2；并发可设 1–4，变更即时生效。质量和并发偏好写到 `%LOCALAPPDATA%\\VrcVideoWorkbench\\preferences.json`，损坏配置回退默认值。
- 下载结果保留在 `%LOCALAPPDATA%\\VrcVideoWorkbench\\downloads\\<task-id>`，任务详情展示文件路径。Step 8 再将在线下载结果串接本地格式处理和上传全链路。

## 验收

- Release 构建：通过，0 warning、0 error。
- 自动化测试：覆盖 JSON 元数据和画质列表、三种格式选择、进度解析、错误映射、内网 IP 拒绝、偏好读写/损坏恢复及动态并发限流。
- 真实平台下载不属于自动化测试，避免对用户账号、平台服务或有版权的视频发起请求；测试使用假进程验证参数和输出行为。

## yt-dlp 参数依据

嵌入调用使用官方文档建议的 `--dump-single-json` 获取元数据，并通过 `--progress-template` 输出可解析的进度；画质格式选择采用 yt-dlp 的 format selector。详见 [yt-dlp README](https://github.com/yt-dlp/yt-dlp#embedding-yt-dlp) 与 [格式选择章节](https://github.com/yt-dlp/yt-dlp#format-selection)。

## 用户操作

首次下载在线视频前，在“设置”中分别同意并安装“视频解析组件（yt-dlp）”和“媒体处理组件（FFmpeg）”。输入视频页面链接后选择画质并加入队列。仅对你有权访问和保存的内容使用此功能；该功能不提供 Cookie 导入，也不绕过登录、地区或平台访问限制。

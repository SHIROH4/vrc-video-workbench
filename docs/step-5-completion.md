# Step 5 完成记录：本地探测与转码

## 本步交付

- Application 定义媒体探测结果、流信息、进程宿主和工具定位契约；Media 项目实现 `FfmpegMediaProcessor` 与 FFprobe JSON 解析器，Media 不依赖 Infrastructure。
- 探测内容包括容器、格式品牌、时长、文件大小、编码、宽高、像素格式、平均/名义帧率、采样率、声道数及音视频流。
- 兼容策略：视频流必须为 H.264、`yuv420p`、MP4 容器；音频流均为 AAC，或无音轨。兼容输入返回原路径，不复制、不转码。
- 非兼容输入使用 H.264 `libx264` / CRF 20 / `medium`、AAC 192 kbit/s、`yuv420p`、`+faststart`。音轨为可选映射，静音视频不会被强制添加音轨。
- 临时 MP4 写入 `%LOCALAPPDATA%\VrcVideoWorkbench\processing`。FFmpeg 成功后由 FFprobe 再次确认输出兼容，再发布为唯一名称的结果文件；失败、取消或输出校验失败时删除临时文件，源文件保持不变。
- 本地文件加入队列后自动探测；需要转码的任务最多 1 个并行，探测最多 2 个并行。任务详情展示探测信息、阶段、进度和输出路径；未安装 FFmpeg 时提示用户去设置安装，再重试任务。

## 主要实现

- `src/VrcWorkbench.Application/Abstractions.cs`
- `src/VrcWorkbench.Media/MediaProbeJsonParser.cs`
- `src/VrcWorkbench.Media/FfmpegMediaProcessor.cs`
- `src/VrcWorkbench.Infrastructure/MediaTools/ExternalProcessRunner.cs`
- `src/VrcWorkbench.App/ViewModels.cs`、`MainWindow.axaml.cs`、`MainWindow.axaml`

## 验收结果

- Release 构建：通过，0 warning、0 error。
- 自动化测试：27 项通过（Domain 7、Application 2、Infrastructure 10、Media 单元测试 5、真实集成测试 3）。
- 真实测试使用机器已有的 FFmpeg 9.1 Gyan full build，通过设置 `VRC_TEST_FFMPEG_PATH` 启用；不会下载该工具，也不会接触用户视频文件。
- 合成的 4 秒 AVI（320×180，MPEG-4 Part 2 + MP3）由 434,994 字节转为 282,355 字节 MP4，耗时 269 ms；输出检查为 H.264/AAC/yuv420p，源文件 SHA-256 不变。该合成图样的结果用于验证流程与耗时，不代表真实素材的质量或体积比例。
- 真实集成测试还验证了兼容 MP4 跳过转码、无音轨 WebM 转码后仍无音轨，以及 60 秒可变帧率视频的时长与帧率探测。

## 用户操作

如果任务显示“尚未安装 FFmpeg”，打开“设置” → “媒体处理组件” → “安装 / 检查更新” → 查看许可证和下载来源 → 选择“同意并下载”。回到任务队列后选中失败任务并点“重试”。

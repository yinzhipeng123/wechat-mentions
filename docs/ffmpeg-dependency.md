# FFmpeg 本地解码依赖

0.4.0 经用户确认增加 FFmpeg，用于将已经在本机、已经关联到当前账号消息的 WXGF 图片解码为 PNG，以及完整验证其他图片。它是单独子进程，与主程序通过受限本机文件和管道通信，不联网获取附件。

## 固定构建与校验

- 上游项目：<https://ffmpeg.org/>。
- FFmpeg 下载页列出的 Windows 构建提供方：<https://ffmpeg.org/download.html>；构建仓库 <https://github.com/FFmpeg-Builds/FFmpeg-Builds>。
- 构建：`n8.1.3-41-ga8029b6528-20261127`，`win64-lgpl-shared-8.1`。
- 固定下载：<https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-11-27-12-42/ffmpeg-n8.1.3-41-ga8029b6528-win64-lgpl-shared-8.1.zip>。
- ZIP 大小：81,544,084 字节。
- ZIP SHA-256：`bb63313643f91add6ab97f546c216b07378476f4953f983c9e1c8875f4ff9558`，与该发布的 `checksums.sha256` 一致。
- 精简运行时总大小：168,157,696 字节。仅保留 `ffmpeg.exe`、`avcodec-62.dll`、`avdevice-62.dll`、`avfilter-11.dll`、`avformat-62.dll`、`avutil-60.dll`、`swresample-6.dll`、`swscale-9.dll`；不分发 ffplay/ffprobe。
- 逐文件大小和 SHA-256 见 `licenses/FFmpeg/RUNTIME-MANIFEST.json`，实际编译选项见同目录 `BUILD-CONFIGURATION.txt`。

运行 `scripts/prepare_ffmpeg.ps1` 可下载或复用 `build/ffmpeg-validation.zip`。先验证归档 SHA-256，再验证全部目标文件 SHA-256 和长度，全部通过后写到 `build/ffmpeg-runtime`。可显式传入 `-ArchivePath`。脚本只有在固定摘要匹配时才会使用文件，不会跟随 latest 版本变化。

开发模式查找 `build/ffmpeg-runtime/ffmpeg.exe`；发行包查找 Python reader 可执行文件同级的 `ffmpeg/ffmpeg.exe`。文件须保持在一起，允许用户替换动态库或整个兼容运行时。

## 实际使用边界

WXGF 支持已经验证的静态 `0x13` 单图层及 `0x12` 透明度/彩色双图层。每个图层要求且仅允许一个 HEVC picture，解码最多两帧后检查输出只有一个完整 PNG，防止静默截取未知多帧资源的第一帧。`0x12` 先灰度透明层、后彩色层，合成 RGBA；头部显示尺寸与解码尺寸仅允许一致或编码补齐一像素，不任意缩放。

输入仅开放管道协议，合成阶段只开放本机 file/pipe，禁止网络协议。子进程隐藏、单线程解码、单操作 45 秒超时，支持取消，只终止本工具启动的进程。日志丢弃以免资源名或私密参数进入输出。临时图片位于本工具的工作目录，完成或异常时清理。

## 随包许可与对应源码

本构建使用 LGPLv3。程序 ZIP 的 `licenses/FFmpeg/` 包含 LGPL/GPL 相关全文、FFmpeg 许可说明、第三方库原始许可与通知、编译器运行时通知，以及来源索引。`NOTICES.md` 是入口；其中的许可证只适用于各自组件，不为本项目另行指定许可证。FFmpeg 官方许可说明：<https://ffmpeg.org/legal.html>。

本项目 [v0.4.0 Releases](https://github.com/yinzhipeng123/wechat-mentions/releases/tag/v0.4.0) 同时提供以下材料。日常运行只需程序 ZIP，源码包用于检查、修改和重建组件。

| 发布资产 | 内容 |
| --- | --- |
| `FFmpeg-n8.1.3-41-ga8029b6528-sources-core.zip` | FFmpeg 固定提交源码、上游构建脚本和补丁、rav1e 补充源码、许可、构建身份和重建辅助脚本 |
| `FFmpeg-n8.1.3-41-ga8029b6528-sources-deps-1.zip` | 固定构建使用的依赖源码，第 1 组 |
| `FFmpeg-n8.1.3-41-ga8029b6528-sources-deps-2.zip` | 固定构建使用的依赖源码，第 2 组 |
| `FFmpeg-n8.1.3-41-ga8029b6528-sources-deps-3.zip` | 固定构建使用的依赖源码，第 3 组 |
| `FFmpeg-n8.1.3-41-ga8029b6528-sources.sha256` | 上述源码 ZIP 的 SHA-256 校验值 |

四个 ZIP 都是独立可读的归档，解压到同一个目录即可合并为 `FFmpeg-n8.1.3-41-ga8029b6528-sources`。三个依赖包合计保存 84 个上游源码缓存归档，保留原始字节；清单记录每个归档的大小和 SHA-256。核心包的 `README.md`、`source-manifest.json` 与 `BUILD-IDENTITY.json` 说明目录、逐文件校验和重建方式。

固定 FFmpeg 提交为 `a8029b6528fecbcb5d99b331cfc76e6467b9bc77`，构建脚本提交为 `d05871a37b5fc80e00714c708edec35c7b9ebfb0`。依赖源码来自同次上游 Actions 构建 `45996323650` 的缓存资产 `15196890795`；下载的完整缓存大小为 2,257,452,705 字节，SHA-256 为 `f2dfec5bd679d268a616db06d94d0fe90981caa39deec2e2af550c402bb87ed3`，验证后只取该变体实际使用的归档。源码内的子模块、librsvg vendored crates，以及补充的 rav1e registry crates 均已检查并保留相应索引。

## 重建边界

材料包含固定源码、补丁、配置、构建命令、镜像摘要与辅助脚本；没有声称已重新构建出逐字节相同的运行时。上游默认脚本使用可变化的分支、镜像标签、日期以及 `cargo update cc`。历史构建缓存未记录这次 Cargo 更新后的精确宿主构建工具版本；核心包的 `rav1e-support/README.md` 明确记录已核对的运行时源码版本和这项限制。重建时请按核心包说明固定镜像并检查脚本，不要把重新运行上游默认命令视作完全复现。

本工具不修改 FFmpeg 二进制。FFmpeg 通过独立进程运行，共享库与可执行文件允许替换为兼容的修改版本；请保留程序所需文件名。修改后支持的图片格式与验证结果可能变化。本工具的分发说明不限制为调试该组件的修改而进行的修改或逆向工程。源码包不包含一般用途的编译工具和操作系统镜像；相关身份与运行时通知在可取得时记录于核心包中。

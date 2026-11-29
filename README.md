# WeChat Mentions · 微信 @我

Windows 个人微信的历史消息助手：汇总 @我、查看待回复联系人，并备份文件与照片。

**本地试用版：0.9.0（尚未发布）｜公开稳定版：0.8.1｜Windows x64｜个人微信 4.2.0.53｜.NET Framework 4.8**

## 功能

| 功能 | 可以做什么 |
| --- | --- |
| 历史 @我 | 汇总群聊中直接 @你的消息，查看发送人、时间和正文；可选包含 @所有人。 |
| 多账号 | 分账号查看消息、待回复联系人和备份清单。 |
| 回复状态 | 群内后续发言后标为“我已回复”；私下处理的消息可手动标记、撤销。 |
| 沟通助手 | 统计一对一私聊中尚未回复的联系人，按等待最久排序，显示“7天10个小时未回复”等时长；对方追问不会重置计时。 |
| 文件与照片备份 | 备份本机可读取的历史及新增收发附件，包含私聊和群聊；记录谁发给谁、时间、原名和保存位置，可导出 CSV。 |
| 减少重复备份 | 同账号中内容完全相同的文件、照片尽量共用一份，每次收发记录仍保留；不同账号分开，已有重复副本不自动删除。 |
| 筛选与复制 | 按账号、群聊、日期、状态筛选；备份表格支持逐列输入筛选，右键复制完整姓名、单元格、整行或选择文字。 |
| 绿色界面 | 统一绿色主题、圆角按钮与卡片，标题带原创小猫；保留可复制文字、调节列宽和 Windows 显示缩放。 |
| 桌面狸花猫（0.9.0 试用） | 原创狸花猫，带回窝、出窝动画。工作日 09:00 出窝、17:00 回窝，周末休息；支持喂食提醒、单击唤醒和自定义作息。 |
| 同步打字（0.9.0 试用） | 右键小猫切换“日常陪伴 / 同步打字”；按键时小猫跟着敲键盘，对应键帽亮起。默认日常陪伴，键盘互动仅在本机呈现，不记录输入内容。 |
| 在线更新 | 自动比较 GitHub / Gitee 正式版本，也可固定选择来源；确认后下载、校验、安装并重启，保留本机设置和备份。 |

## 下载与使用

目前公开下载仍是 **0.8.1 稳定版**：[GitHub Releases](https://github.com/yinzhipeng123/wechat-mentions/releases/tag/v0.8.1) · [Gitee Releases](https://gitee.com/yinzhipeng123/wechat-mentions/releases/tag/v0.8.1)。下载 **`WechatMentions-0.8.1-win-x64.zip`**。项目仓库：[GitHub](https://github.com/yinzhipeng123/wechat-mentions) · [Gitee](https://gitee.com/yinzhipeng123/wechat-mentions)。

**0.9.0 本轮仅在本机编译试用，尚未上传或通过在线更新推送。** 狸花猫和同步打字的使用方法见 [桌面宠物](docs/desktop-pet.md)。

1. 完整解压，保留 `reader` 等文件夹，双击 `WechatMentions.exe`；运行不需要安装 Python。
2. 登录电脑版微信，选择对应账号，读取历史 @我；点击“沟通助手”读取待回复统计。
3. 在“文件与照片备份”中选择备份目录和账号，启用持续备份。默认目录为 `D:\WeChatMentionsBackup`，工具运行期间持续处理。

**0.5.3 及更早版本首次升级需手动下载**：从旧版工具的托盘菜单选择“退出”，完整解压新版后运行。已有设置、手动标记和备份可以继续使用。

主界面和托盘提供“检查更新”。0.8.0 起支持“自动 / GitHub / Gitee”：自动选取成功检查到的最高正式版本，同版本优先 Gitee；固定来源不会自动换源。默认自动检查频率保持不变，可关闭、稍后处理或跳过版本。下载可取消，安装前会等待后台任务结束。详见 [在线更新](docs/online-updates.md)。

0.8.1 对 Gitee 官方站点、API 和 foruda 资产服务优先直连，连接不可用时才尝试系统代理；GitHub 继续使用系统代理。程序不会修改 Windows 代理设置，使用现有更新渠道选择即可。

0.6.0、0.7.0、0.7.1 的在线更新仍只使用 GitHub；升级到 0.8 系列后才能选择来源。也可从 Gitee 手动下载完整便携包完成首次升级。**0.8.0 公开发布后因慢速下载策略问题转为预发布，推荐使用修订版 0.8.1。**

仅覆盖本机保存且可读取的历史。已过期且本机无副本的附件无法恢复；缩略图不算完整照片备份。沟通助手的新消息和回复状态需点击“刷新统计”更新，无法确认的记录会提示“需核实”。目前只支持上述微信版本。

详细操作、备份状态及本机数据位置见 [使用说明](docs/usage.md)。

## 手动编译

准备 **Windows x64、.NET Framework 4.8、Python 3.10 x64**；使用下方克隆命令还需安装 Git，也可使用源码 ZIP。无需安装 Visual Studio 或 PyCharm，编译时不需要登录微信。下方步骤适用于各版本源码；目前克隆公开仓库得到的是稳定版，试用 0.9.0 请使用本机这份源码。

在 PowerShell 中执行：

```powershell
git clone https://github.com/yinzhipeng123/wechat-mentions.git
cd wechat-mentions
py -3.10 -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements-build.txt
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

若下载的是源码 ZIP，在解压目录打开 PowerShell，从 `py -3.10 -m venv .venv` 开始执行。编译脚本使用 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`；缺少该编译器时请先安装 .NET Framework 4.8。

默认构建会运行测试、编译主程序和更新程序、打包读取组件并准备图片解码组件。首次构建需要联网安装依赖和下载固定版本的 FFmpeg，请使用上方完整构建命令。

在本机 0.9.0 源码目录构建成功后得到以下文件；其他版本按其构建脚本中的版本号输出：

```text
dist/WechatMentions-0.9.0/                 # 可直接运行的完整程序目录
dist/WechatMentions-0.9.0-win-x64.zip      # 本地试用便携包
dist/WechatMentions-0.9.0-win-x64.zip.sha256
```

## 隐私与第三方组件

消息和附件在本机处理。更新功能仅访问 GitHub / Gitee 上固定的 `yinzhipeng123/wechat-mentions` 仓库及其发行资产，不上传微信数据。主窗口底部提供 TeamBotGo 官网入口，仅在点击或按 Enter 后由系统浏览器访问，不会自动打开。发布的源码与便携包不包含个人微信账号、聊天记录、备份文件或本机配置。运行时设置与临时读取文件位于 `%LOCALAPPDATA%\WechatMentions`，备份文件与收发清单位于所选备份目录；清理方式见 [使用说明](docs/usage.md#数据处理与移除)。

本项目是独立第三方工具，与腾讯或微信官方无关联。桌面宠物为原创程序绘制，无需下载美术素材；同步打字不保存按键历史、不上传输入，也不会替用户发送按键。程序包保留第三方许可证；图片组件说明见 [FFmpeg 依赖文档](docs/ffmpeg-dependency.md)，对应组件源码与构建资料可从 [v0.4.0 Releases](https://github.com/yinzhipeng123/wechat-mentions/releases/tag/v0.4.0) 获取。版本变化见 [0.9.0 试用记录](docs/releases/v0.9.0.md) 和 [0.8.1 稳定版记录](docs/releases/v0.8.1.md)。

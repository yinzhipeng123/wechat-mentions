# 产品展示素材

产品主页与仓库 README 的界面图使用软件自身的 WinForms 界面渲染。账号、人物、群聊、消息、文件名、时间和统计数字全部来自固定的虚构演示数据，不来自微信聊天记录。每张图片顶部均包含“演示数据”标记。

在 Windows 上重新生成：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\render_demo_screenshots.ps1
```

此脚本使用 .NET Framework 编译器编译独立演示入口 `scripts/DemoScreenshots.cs`，生成三张 `site/assets/screenshots/*-demo.png`，并将主图同步至本目录。它不启动软件主入口，不连接微信，不加载用户设置或真实备份清单，也不需要 Python 或微信登录。

修改展示内容时请直接编辑脚本中的虚构数据。不要将真实微信截图、聊天导出、个人配置或备份文件放进这些公开目录。

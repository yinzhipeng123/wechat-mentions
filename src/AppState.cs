using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;

namespace WechatMentions
{
    internal sealed class SourceStatus
    {
        public string State { get; set; }
        public string Headline { get; set; }
        public string Detail { get; set; }
        public string ClientVersion { get; set; }
        public string Coverage { get; set; }
        public string LastSuccess { get; set; }
        public bool IsRefreshing { get; set; }

        public static SourceStatus Unavailable(string version, bool running)
        {
            return new SourceStatus {
                State = "unavailable", Headline = "尚未读取历史消息",
                Detail = running
                    ? "已检测到微信。点击读取历史，核对当前账号并查询本机历史提及。"
                    : "未检测到运行中的微信。请启动并登录微信后，点击读取历史。",
                ClientVersion = string.IsNullOrEmpty(version) ? "未检测到" : version,
                Coverage = "未验证", LastSuccess = "尚无", IsRefreshing = false
            };
        }
    }

    // This probe intentionally reads executable metadata only. It has no message DB access.
    internal static class ClientProbe
    {
        public static SourceStatus Detect()
        {
            bool running = false;
            string version = null;
            foreach (string name in new[] { "Weixin", "WeChat" })
            {
                foreach (Process process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        running = true;
                        try {
                            string found = FileVersionInfo.GetVersionInfo(process.MainModule.FileName).FileVersion;
                            if (!string.IsNullOrEmpty(found)) version = found;
                        }
                        catch (System.ComponentModel.Win32Exception) { }
                        catch (InvalidOperationException) { }
                    }
                }
            }
            if (version == null)
            {
                string[] candidates = {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tencent", "Weixin", "Weixin.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tencent", "Weixin", "Weixin.exe"),
                    @"D:\Program Files\Tencent\Weixin\Weixin.exe"
                };
                foreach (string path in candidates)
                {
                    if (!File.Exists(path)) continue;
                    try { version = FileVersionInfo.GetVersionInfo(path).FileVersion; break; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            return SourceStatus.Unavailable(version, running);
        }
    }

    internal static class AppSettings
    {
        public static string DirectoryPath {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WechatMentions"); }
        }
    }

    internal static class DisplayPolicy
    {
        public static Point Clamp(Point point, Size size, Rectangle area)
        {
            return new Point(Math.Max(area.Left, Math.Min(point.X, area.Right - size.Width)),
                Math.Max(area.Top, Math.Min(point.Y, area.Bottom - size.Height)));
        }
    }
}

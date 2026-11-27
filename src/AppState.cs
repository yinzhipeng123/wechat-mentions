using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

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

    internal sealed class AppSettings
    {
        public bool AlwaysVisible;
        public Point? ButtonPosition;
        public static string DirectoryPath {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WechatMentions"); }
        }

        public static AppSettings Load(string path)
        {
            AppSettings result = new AppSettings();
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length > 4096) return result;
                string[] lines = File.ReadAllLines(path);
                int x = 0, y = 0;
                bool hasX = false, hasY = false;
                foreach (string line in lines)
                {
                    string[] pair = line.Split(new[] { '=' }, 2);
                    if (pair.Length != 2) continue;
                    if (pair[0] == "alwaysVisible") result.AlwaysVisible = pair[1] == "true";
                    if (pair[0] == "x") hasX = int.TryParse(pair[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out x);
                    if (pair[0] == "y") hasY = int.TryParse(pair[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y);
                }
                if (hasX && hasY) result.ButtonPosition = new Point(x, y);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return result;
        }

        public bool Save(string path)
        {
            string temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                StringBuilder text = new StringBuilder("alwaysVisible=" + (AlwaysVisible ? "true" : "false") + "\n");
                if (ButtonPosition.HasValue)
                {
                    text.Append("x=" + ButtonPosition.Value.X.ToString(CultureInfo.InvariantCulture) + "\n");
                    text.Append("y=" + ButtonPosition.Value.Y.ToString(CultureInfo.InvariantCulture) + "\n");
                }
                File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    internal static class DisplayPolicy
    {
        public static bool ShouldShow(bool alwaysVisible, bool isOwnProcess, string foregroundName)
        {
            return alwaysVisible || isOwnProcess ||
                string.Equals(foregroundName, "Weixin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(foregroundName, "WeChat", StringComparison.OrdinalIgnoreCase);
        }

        public static Point Clamp(Point point, Size size, Rectangle area)
        {
            return new Point(Math.Max(area.Left, Math.Min(point.X, area.Right - size.Width)),
                Math.Max(area.Top, Math.Min(point.Y, area.Bottom - size.Height)));
        }
    }
}

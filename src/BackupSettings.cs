using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    internal sealed class BackupSettings
    {
        public int Version { get; set; }
        public string Root { get; set; }
        public bool Enabled { get; set; }
        public int IntervalSeconds { get; set; }
        public List<string> AccountIds { get; set; }
        public bool AccountsConfigured { get; set; }
        public string LoadError { get; private set; }

        public BackupSettings()
        {
            Version = 1;
            Root = @"D:\WeChatMentionsBackup";
            IntervalSeconds = 60;
            AccountIds = new List<string>();
        }

        public static BackupSettings Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return new BackupSettings();
                if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException();
                BackupSettings result = new JavaScriptSerializer().Deserialize<BackupSettings>(File.ReadAllText(path, Encoding.UTF8));
                if (result == null || result.Version != 1 || result.AccountIds == null ||
                    result.IntervalSeconds < 10 || result.IntervalSeconds > 86400 || !ValidRoot(result.Root))
                    throw new InvalidDataException();
                result.AccountIds = result.AccountIds.Where(id => !String.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
                return result;
            }
            catch (Exception error)
            {
                // Framework type converters can wrap malformed JSON numeric values
                // in a plain Exception. Keep unreadable settings in place and pause.
                if (error is OutOfMemoryException || error is StackOverflowException || error is System.Threading.ThreadAbortException) throw;
                return new BackupSettings { LoadError = "备份设置无法读取，已暂停。原备份和清单仍保留，请检查后重新保存设置。" };
            }
        }

        public static bool ValidRoot(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || path.Length > 150 || !System.Text.RegularExpressions.Regex.IsMatch(path, @"\A[A-Za-z]:[\\/]")) return false;
            try
            {
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
                return full.Length > 3 && !full.StartsWith(@"\\", StringComparison.Ordinal);
            }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (PathTooLongException) { return false; }
        }

        public bool Save(string path, out string error)
        {
            error = null;
            if (!ValidRoot(Root) || IntervalSeconds < 10 || IntervalSeconds > 86400 || AccountIds == null)
            { error = "请填写有效的本机备份目录和 10 至 86400 秒的检查间隔。"; return false; }
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                byte[] bytes = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer().Serialize(this));
                using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                LoadError = null;
                return true;
            }
            catch (IOException) { error = "备份设置未保存，请检查磁盘空间和目录权限。"; return false; }
            catch (UnauthorizedAccessException) { error = "备份设置未保存，请检查目录权限。"; return false; }
            finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        public BackupSettings Copy()
        {
            return new BackupSettings { Version = Version, Root = Root, Enabled = Enabled, IntervalSeconds = IntervalSeconds,
                AccountIds = new List<string>(AccountIds), AccountsConfigured = AccountsConfigured };
        }
    }
}

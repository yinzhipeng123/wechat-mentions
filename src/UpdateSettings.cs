using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    // Update preferences are independent from account, reply and backup data.
    internal sealed class UpdateSettings
    {
        internal bool AutoCheck = true;
        internal UpdateChannel Channel = UpdateChannel.Auto;
        internal DateTime? LastCheckUtc;
        internal string SkippedVersion;
        internal string LoadError;

        private sealed class Document
        {
            public int Version { get; set; }
            public bool AutoCheck { get; set; }
            public string Channel { get; set; }
            public string LastCheckUtc { get; set; }
            public string SkippedVersion { get; set; }
        }

        internal static UpdateSettings Load(string path)
        {
            try
            {
                if (new FileInfo(path).Length > 16384) throw new FormatException();
                Document data = new JavaScriptSerializer().Deserialize<Document>(File.ReadAllText(path, Encoding.UTF8));
                if (data == null || data.Version != 1) throw new FormatException();
                DateTime timestamp;
                DateTime? last = null;
                if (!String.IsNullOrEmpty(data.LastCheckUtc))
                {
                    if (!DateTime.TryParseExact(data.LastCheckUtc, "o", CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out timestamp) || timestamp.Kind != DateTimeKind.Utc)
                        throw new FormatException();
                    last = timestamp;
                }
                Version skipped;
                if (!String.IsNullOrEmpty(data.SkippedVersion) && !Version.TryParse(data.SkippedVersion, out skipped))
                    throw new FormatException();
                UpdateChannel channel = UpdateChannel.Auto;
                if (!String.IsNullOrEmpty(data.Channel) &&
                    (!Enum.TryParse<UpdateChannel>(data.Channel, false, out channel) || !Enum.IsDefined(typeof(UpdateChannel), channel)))
                    throw new FormatException();
                return new UpdateSettings { AutoCheck = data.AutoCheck, LastCheckUtc = last,
                    SkippedVersion = data.SkippedVersion, Channel = channel };
            }
            catch (FileNotFoundException) { return new UpdateSettings(); }
            catch (DirectoryNotFoundException) { return new UpdateSettings(); }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is UnauthorizedAccessException) && !(error is ArgumentException)
                    && !(error is InvalidOperationException) && !(error is FormatException)) throw;
                return new UpdateSettings { AutoCheck = false,
                    LoadError = "更新设置无法读取，已暂停自动检查。可手动检查，或重新勾选自动检查以保存设置。" };
            }
        }

        internal bool Save(string path, out string error)
        {
            string temporary = null;
            error = null;
            try
            {
                string full = Path.GetFullPath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var document = new Document { Version = 1, AutoCheck = AutoCheck,
                    Channel = Channel.ToString(),
                    LastCheckUtc = LastCheckUtc.HasValue ? LastCheckUtc.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) : null,
                    SkippedVersion = SkippedVersion };
                byte[] bytes = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer().Serialize(document));
                using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (File.Exists(full)) File.Replace(temporary, full, null);
                else File.Move(temporary, full);
                LoadError = null;
                return true;
            }
            catch (Exception failure)
            {
                if (!(failure is IOException) && !(failure is UnauthorizedAccessException) && !(failure is ArgumentException)
                    && !(failure is NotSupportedException)) throw;
                error = "更新设置未保存，本次选择仅在本次运行有效。请检查设置目录是否可写。";
                return false;
            }
            finally
            {
                if (temporary != null)
                {
                    try { File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }
}

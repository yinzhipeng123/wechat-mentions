using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    // Only pet time-slot keys and a manual sleep deadline are stored here.
    // No account, message, file path or contact information enters this model.
    internal sealed class PetActivityState
    {
        internal readonly HashSet<string> RemindedSlots = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> FedSlots = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> BedtimeRemindedDates = new HashSet<string>(StringComparer.Ordinal);
        internal DateTime? ManualNestUntil;
        public string LoadError { get; private set; }

        private sealed class Document
        {
            public int Version { get; set; }
            public List<string> RemindedSlots { get; set; }
            public List<string> FedSlots { get; set; }
            public List<string> BedtimeRemindedDates { get; set; }
            public string ManualNestUntil { get; set; }
        }

        public static PetActivityState Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return new PetActivityState();
                if (new FileInfo(path).Length > 262144) throw new InvalidDataException();
                Document data = new JavaScriptSerializer().Deserialize<Document>(File.ReadAllText(path, Encoding.UTF8));
                if (data == null || data.Version != 1 || !ValidSlots(data.RemindedSlots) || !ValidSlots(data.FedSlots) ||
                    data.BedtimeRemindedDates == null || data.BedtimeRemindedDates.Count > 2048 ||
                    data.BedtimeRemindedDates.Any(value => !ValidDate(value))) throw new InvalidDataException();
                PetActivityState result = new PetActivityState();
                result.RemindedSlots.UnionWith(data.RemindedSlots);
                result.FedSlots.UnionWith(data.FedSlots);
                result.BedtimeRemindedDates.UnionWith(data.BedtimeRemindedDates);
                if (!String.IsNullOrEmpty(data.ManualNestUntil))
                {
                    DateTime until;
                    if (!DateTime.TryParseExact(data.ManualNestUntil, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out until)) throw new InvalidDataException();
                    result.ManualNestUntil = DateTime.SpecifyKind(until, DateTimeKind.Local);
                }
                return result;
            }
            catch (Exception error)
            {
                if (error is OutOfMemoryException || error is StackOverflowException || error is System.Threading.ThreadAbortException) throw;
                return new PetActivityState { LoadError = "宠物日程记录无法读取，已重新开始记录。其他数据不受影响。" };
            }
        }

        private static bool ValidSlots(List<string> slots)
        {
            if (slots == null || slots.Count > 2048) return false;
            foreach (string slot in slots)
            {
                if (String.IsNullOrEmpty(slot) || slot.Length != 16 || slot[10] != '|' || !ValidDate(slot.Substring(0, 10))) return false;
                TimeSpan time;
                if (!TimeSpan.TryParseExact(slot.Substring(11), @"hh\:mm", CultureInfo.InvariantCulture, out time) ||
                    time < TimeSpan.Zero || time >= TimeSpan.FromDays(1)) return false;
            }
            return true;
        }

        private static bool ValidDate(string date)
        {
            DateTime result;
            return DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
        }

        internal bool Prune(DateTime now)
        {
            // Keep two months of keys so short clock corrections cannot repeat a
            // reminder. Retention is bounded independently of runtime duration.
            string oldest = now.Date.AddDays(-60).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string newest = now.Date.AddDays(60).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            Predicate<string> expired = key => String.CompareOrdinal(key.Substring(0, 10), oldest) < 0 ||
                String.CompareOrdinal(key.Substring(0, 10), newest) > 0;
            int removed = RemindedSlots.RemoveWhere(expired) + FedSlots.RemoveWhere(expired) + BedtimeRemindedDates.RemoveWhere(expired);
            return removed > 0;
        }

        public bool Save(string path, out string error)
        {
            error = null;
            string temporary = null;
            try
            {
                string full = Path.GetFullPath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
                Document data = new Document {
                    Version = 1,
                    RemindedSlots = RemindedSlots.OrderBy(value => value, StringComparer.Ordinal).ToList(),
                    FedSlots = FedSlots.OrderBy(value => value, StringComparer.Ordinal).ToList(),
                    BedtimeRemindedDates = BedtimeRemindedDates.OrderBy(value => value, StringComparer.Ordinal).ToList(),
                    ManualNestUntil = ManualNestUntil.HasValue ? ManualNestUntil.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null
                };
                byte[] bytes = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer().Serialize(data));
                using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (File.Exists(full)) File.Replace(temporary, full, null);
                else File.Move(temporary, full);
                LoadError = null;
                return true;
            }
            catch (IOException) { error = "宠物日程记录未保存，请检查磁盘空间和目录权限。"; return false; }
            catch (UnauthorizedAccessException) { error = "宠物日程记录未保存，请检查目录权限。"; return false; }
            catch (ArgumentException) { error = "宠物日程记录未保存，设置路径无效。"; return false; }
            catch (NotSupportedException) { error = "宠物日程记录未保存，设置路径无效。"; return false; }
            finally
            {
                if (temporary != null)
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }
}

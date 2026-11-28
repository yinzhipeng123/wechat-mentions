using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    // Only identity hashes and marker times are persisted; no names or bodies.
    internal sealed class ReplyStateStore
    {
        private const int SchemaVersion = 1;
        private readonly string path;
        private Dictionary<string, Marker> markers = new Dictionary<string, Marker>(StringComparer.Ordinal);
        private bool loadFailed;
        public string Error { get; private set; }

        public sealed class Marker
        {
            public string AccountId { get; set; }
            public string MessageId { get; set; }
            public string IdentityType { get; set; }
            public string IdentityScope { get; set; }
            public string IdentityFingerprint { get; set; }
            public string MarkedAt { get; set; }
        }

        public sealed class Document
        {
            public int Version { get; set; }
            public List<Marker> Markers { get; set; }
        }

        public ReplyStateStore(string filePath)
        {
            path = Path.GetFullPath(filePath);
            Load();
        }

        public static string DefaultPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WechatMentions", "reply-state.json"); }
        }

        private static bool Hash(string value)
        {
            return value != null && Regex.IsMatch(value, "\\A[a-f0-9]{64}\\z", RegexOptions.CultureInvariant);
        }

        public static bool CanPersist(HistoryRecord record)
        {
            return record != null && Hash(record.Id) && Hash(record.IdentityScope) && Hash(record.IdentityFingerprint)
                && (record.IdentityType == "server" || record.IdentityType == "local-epoch");
        }

        private static string Key(string account, string id, string kind, string scope, string fingerprint)
        {
            using (SHA256 hash = SHA256.Create())
            {
                byte[] digest = hash.ComputeHash(Encoding.UTF8.GetBytes(String.Join("\n", new[] { account, id, kind, scope, fingerprint })));
                return BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant();
            }
        }

        private void Load()
        {
            if (!File.Exists(path)) return;
            try
            {
                if (new FileInfo(path).Length > 32 * 1024 * 1024) throw new InvalidDataException();
                JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
                Document document = serializer.Deserialize<Document>(File.ReadAllText(path, Encoding.UTF8));
                if (document == null || document.Version != SchemaVersion || document.Markers == null || document.Markers.Count > 100000)
                    throw new InvalidDataException();
                Dictionary<string, Marker> loaded = new Dictionary<string, Marker>(StringComparer.Ordinal);
                foreach (Marker marker in document.Markers)
                {
                    DateTimeOffset stamp;
                    if (marker == null || String.IsNullOrWhiteSpace(marker.AccountId) || marker.AccountId.Length > 256 || marker.AccountId.Contains("\n")
                        || !CanPersist(new HistoryRecord { Id = marker.MessageId, IdentityType = marker.IdentityType,
                            IdentityScope = marker.IdentityScope, IdentityFingerprint = marker.IdentityFingerprint })
                        || !DateTimeOffset.TryParse(marker.MarkedAt, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind, out stamp)) throw new InvalidDataException();
                    string key = Key(marker.AccountId, marker.MessageId, marker.IdentityType, marker.IdentityScope, marker.IdentityFingerprint);
                    if (loaded.ContainsKey(key)) throw new InvalidDataException();
                    loaded.Add(key, marker);
                }
                markers = loaded;
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is ArgumentException
                    || error is InvalidOperationException || error is FormatException || error is OverflowException
                    || error.InnerException is FormatException || error.InnerException is OverflowException)) throw;
                loadFailed = true;
                Error = "手动标记文件读取失败，原文件已保留；为避免覆盖旧标记，暂时不能保存新的标记。";
            }
        }

        public void Apply(HistoryResult result)
        {
            if (result == null || result.Records == null) return;
            foreach (HistoryRecord record in result.Records)
            {
                Marker marker;
                bool marked = CanPersist(record) && markers.TryGetValue(Key(result.AccountId, record.Id,
                    record.IdentityType, record.IdentityScope, record.IdentityFingerprint), out marker);
                // Query again to avoid relying on a possibly unassigned out variable in C# 5.
                if (marked) marker = markers[Key(result.AccountId, record.Id, record.IdentityType, record.IdentityScope, record.IdentityFingerprint)];
                else marker = null;
                record.ManuallyReplied = marker != null;
                record.ManualMarkedAt = marker == null ? null : marker.MarkedAt;
            }
        }

        public bool TrySet(string accountId, HistoryRecord record, bool marked, out string error)
        {
            error = null;
            if (loadFailed) { error = Error; return false; }
            if (String.IsNullOrWhiteSpace(accountId) || accountId.Length > 256 || accountId.Contains("\n") || !CanPersist(record))
            { error = "这条消息的稳定身份未验证，暂时不能持久保存手动标记。"; return false; }
            string key = Key(accountId, record.Id, record.IdentityType, record.IdentityScope, record.IdentityFingerprint);
            Dictionary<string, Marker> updated = new Dictionary<string, Marker>(markers, StringComparer.Ordinal);
            if (marked)
            {
                if (!updated.ContainsKey(key)) updated[key] = new Marker {
                    AccountId = accountId, MessageId = record.Id, IdentityType = record.IdentityType,
                    IdentityScope = record.IdentityScope, IdentityFingerprint = record.IdentityFingerprint,
                    MarkedAt = DateTimeOffset.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture)
                };
            }
            else updated.Remove(key);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".partial";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
                byte[] bytes = Encoding.UTF8.GetBytes(serializer.Serialize(new Document { Version = SchemaVersion,
                    Markers = updated.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value).ToList() }));
                using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                markers = updated;
                record.ManuallyReplied = marked;
                record.ManualMarkedAt = marked ? updated[key].MarkedAt : null;
                Error = null;
                return true;
            }
            catch (Exception failure)
            {
                if (!(failure is IOException || failure is UnauthorizedAccessException || failure is ArgumentException || failure is InvalidOperationException)) throw;
                error = "手动标记保存失败，此次修改未生效，已保存的标记仍保留。";
                Error = error;
                return false;
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}

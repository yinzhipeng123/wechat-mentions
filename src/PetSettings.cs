using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    internal enum PetVisibility
    {
        Always,
        WhenWeChat,
        Hidden
    }

    internal enum PetKind
    {
        BlackCat,
        TabbyCat
    }

    internal enum PetScene
    {
        Companion,
        Typing
    }

    // Pet preferences are deliberately separate from chat, backup and reply data.
    // The JSON document stores times as invariant HH:mm strings so it remains
    // readable and forwards compatible with older settings files.
    internal sealed class PetSettings
    {
        private const int CurrentVersion = 1;
        private const int MaxFileBytes = 64 * 1024;

        public int Version { get; set; }
        public bool Enabled { get; set; }
        public PetVisibility Visibility { get; set; }
        public PetKind Kind { get; set; }
        public PetScene Scene { get; set; }
        public TimeSpan WorkStart { get; set; }
        public TimeSpan SleepStart { get; set; }
        public List<TimeSpan> FeedTimes { get; set; }
        public int CompanionSeconds { get; set; }
        public bool ShowBubbles { get; set; }
        public string LoadError { get; private set; }

        private sealed class Document
        {
            public int Version { get; set; }
            public bool Enabled { get; set; }
            public string Visibility { get; set; }
            public string Kind { get; set; }
            public string Scene { get; set; }
            public string WorkStart { get; set; }
            public string SleepStart { get; set; }
            public List<string> FeedTimes { get; set; }
            public int CompanionSeconds { get; set; }
            public bool ShowBubbles { get; set; }
        }

        public PetSettings()
        {
            Version = CurrentVersion;
            // New installations keep the desktop pet disabled until the user
            // explicitly enables it from the tray or the pet context menu.
            Enabled = false;
            Visibility = PetVisibility.Always;
            Kind = PetKind.TabbyCat;
            Scene = PetScene.Companion;
            WorkStart = new TimeSpan(9, 0, 0);
            SleepStart = new TimeSpan(17, 0, 0);
            FeedTimes = new List<TimeSpan> { new TimeSpan(10, 30, 0), new TimeSpan(15, 0, 0) };
            CompanionSeconds = 300;
            ShowBubbles = true;
        }

        public static PetSettings FromLegacy(AppSettings legacy)
        {
            PetSettings result = new PetSettings();
            if (legacy != null)
            {
                // A legacy settings file proves this is an upgrade from a
                // version where the pet was already enabled by default.
                // Preserve that behavior; a genuinely new installation has
                // no legacy settings and remains disabled.
                result.Enabled = true;
                result.Visibility = legacy.AlwaysVisible ? PetVisibility.Always : PetVisibility.WhenWeChat;
            }
            return result;
        }

        public static PetSettings Load(string path)
        {
            return Load(path, null);
        }

        public static PetSettings Load(string path, AppSettings legacy)
        {
            try
            {
                if (!File.Exists(path)) return FromLegacy(legacy);
                if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException();
                Document data = new JavaScriptSerializer().Deserialize<Document>(File.ReadAllText(path, Encoding.UTF8));
                PetSettings result = Parse(data);
                return result;
            }
            catch (FileNotFoundException) { return FromLegacy(legacy); }
            catch (DirectoryNotFoundException) { return FromLegacy(legacy); }
            catch (Exception error)
            {
                if (error is OutOfMemoryException || error is StackOverflowException || error is System.Threading.ThreadAbortException) throw;
                return new PetSettings { LoadError = "宠物设置无法读取，已使用默认值。请重新保存设置。" };
            }
        }

        private static PetSettings Parse(Document data)
        {
            if (data == null || data.Version != CurrentVersion) throw new InvalidDataException();
            PetVisibility visibility;
            if (!Enum.TryParse<PetVisibility>(data.Visibility, true, out visibility) ||
                !Enum.IsDefined(typeof(PetVisibility), visibility)) throw new InvalidDataException();
            PetKind kind;
            if (!Enum.TryParse<PetKind>(data.Kind, true, out kind) ||
                !Enum.IsDefined(typeof(PetKind), kind)) throw new InvalidDataException();
            // Previous versions only wrote BlackCat. The new artwork replaces
            // that appearance without resetting the user's schedule or reminders.
            if (kind == PetKind.BlackCat) kind = PetKind.TabbyCat;
            PetScene scene;
            // Missing or unfamiliar scene values never enable keyboard input.
            // Keep the remaining preferences when reading older/newer documents.
            if (!Enum.TryParse<PetScene>(data.Scene, true, out scene) ||
                !Enum.IsDefined(typeof(PetScene), scene)) scene = PetScene.Companion;
            TimeSpan work = ParseTime(data.WorkStart);
            TimeSpan sleep = ParseTime(data.SleepStart);
            if (work >= sleep) throw new InvalidDataException();
            if (data.FeedTimes == null || data.FeedTimes.Count > 8) throw new InvalidDataException();
            List<TimeSpan> feeds = data.FeedTimes.Select(ParseTime).Distinct().OrderBy(value => value).ToList();
            if (data.CompanionSeconds < 1 || data.CompanionSeconds > 3600) throw new InvalidDataException();
            return new PetSettings {
                Version = CurrentVersion,
                Enabled = data.Enabled,
                Visibility = visibility,
                Kind = kind,
                Scene = scene,
                WorkStart = work,
                SleepStart = sleep,
                FeedTimes = feeds,
                CompanionSeconds = data.CompanionSeconds,
                ShowBubbles = data.ShowBubbles
            };
        }

        private static TimeSpan ParseTime(string text)
        {
            TimeSpan result;
            if (!TimeSpan.TryParseExact(text, new[] { "hh\\:mm", "h\\:mm" }, CultureInfo.InvariantCulture,
                TimeSpanStyles.None, out result) || result < TimeSpan.Zero || result >= TimeSpan.FromDays(1))
                throw new InvalidDataException();
            return new TimeSpan(result.Hours, result.Minutes, 0);
        }

        private static string FormatTime(TimeSpan value)
        {
            return value.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        }

        public bool Save(string path, out string error)
        {
            error = null;
            string temporary = null;
            try { Validate(); }
            catch (ArgumentException) { error = "请检查宠物的时间设置和陪伴时长。"; return false; }
            try
            {
                string full = Path.GetFullPath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
                Document document = new Document {
                    Version = CurrentVersion,
                    Enabled = Enabled,
                    Visibility = Visibility.ToString(),
                    Kind = Kind.ToString(),
                    Scene = Scene.ToString(),
                    WorkStart = FormatTime(WorkStart),
                    SleepStart = FormatTime(SleepStart),
                    FeedTimes = FeedTimes.OrderBy(value => value).Select(FormatTime).ToList(),
                    CompanionSeconds = CompanionSeconds,
                    ShowBubbles = ShowBubbles
                };
                byte[] bytes = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer().Serialize(document));
                using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (File.Exists(full)) File.Replace(temporary, full, null);
                else File.Move(temporary, full);
                LoadError = null;
                return true;
            }
            catch (IOException) { error = "宠物设置未保存，请检查磁盘空间和设置目录权限。"; return false; }
            catch (UnauthorizedAccessException) { error = "宠物设置未保存，请检查设置目录权限。"; return false; }
            catch (ArgumentException) { error = "宠物设置未保存，设置路径无效。"; return false; }
            catch (NotSupportedException) { error = "宠物设置未保存，设置路径无效。"; return false; }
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

        internal void Validate()
        {
            if (WorkStart < TimeSpan.Zero || WorkStart >= TimeSpan.FromDays(1) ||
                SleepStart < TimeSpan.Zero || SleepStart >= TimeSpan.FromDays(1) || WorkStart >= SleepStart ||
                WorkStart.Ticks % TimeSpan.TicksPerMinute != 0 || SleepStart.Ticks % TimeSpan.TicksPerMinute != 0)
                throw new ArgumentException();
            if (FeedTimes == null || FeedTimes.Count > 8 || FeedTimes.Any(value => value < TimeSpan.Zero || value >= TimeSpan.FromDays(1) || value.Ticks % TimeSpan.TicksPerMinute != 0))
                throw new ArgumentException();
            if (CompanionSeconds < 1 || CompanionSeconds > 3600) throw new ArgumentException();
            if (!Enum.IsDefined(typeof(PetVisibility), Visibility) || !Enum.IsDefined(typeof(PetKind), Kind) ||
                !Enum.IsDefined(typeof(PetScene), Scene)) throw new ArgumentException();
        }

        public PetSettings Copy()
        {
            return new PetSettings {
                Version = Version,
                Enabled = Enabled,
                Visibility = Visibility,
                Kind = Kind,
                Scene = Scene,
                WorkStart = WorkStart,
                SleepStart = SleepStart,
                FeedTimes = FeedTimes == null ? new List<TimeSpan>() : FeedTimes.Distinct().OrderBy(value => value).ToList(),
                CompanionSeconds = CompanionSeconds,
                ShowBubbles = ShowBubbles
            };
        }
    }
}

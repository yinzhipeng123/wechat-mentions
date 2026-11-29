using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace WechatMentions
{
    internal static class PetSettingsUiTests
    {
        private static int assertions;
        private static void Check(bool condition, string message)
        { assertions++; if (!condition) throw new Exception("FAILED: " + message); }

        private static T Field<T>(object form, string name)
        { return (T)form.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form); }

        private static void Drain()
        { for (int i = 0; i < 4; i++) Application.DoEvents(); }

        private static void VerifySettingsUi(string root)
        {
            string path = Path.Combine(root, "pet-settings.json");
            int saves = 0;
            bool allowSave = true;
            using (var form = new PetSettingsForm(proposed => {
                saves++;
                if (!allowSave) return false;
                string error;
                return proposed.Save(path, out error);
            }))
            {
                form.ShowInTaskbar = false;
                form.Opacity = 0;
                form.Open(new PetSettings()); Drain();
                Check(form.Visible, "settings can be opened independently of WeChat");
                var feeds = Field<TextBox>(form, "feedTimes");
                var sleep = Field<DateTimePicker>(form, "sleepStart");
                var work = Field<DateTimePicker>(form, "workStart");
                var minutes = Field<NumericUpDown>(form, "minutes");
                var scene = Field<ComboBox>(form, "scene");
                PetSettings result;
                string message;
                Check(form.TryCollect(out result, out message) && result.CompanionSeconds == 300 && result.FeedTimes.Count == 2,
                    "defaults are fully displayed in editable controls");
                Check(scene.SelectedIndex == 0 && result.Scene == PetScene.Companion && result.Kind == PetKind.TabbyCat,
                    "default tabby scene does not activate keyboard input");
                Check(scene.Items.Count == 2 && scene.DropDownStyle == ComboBoxStyle.DropDownList,
                    "scene selector only offers supported companionship modes");
                scene.SelectedIndex = 1;
                Check(form.TryCollect(out result, out message) && result.Scene == PetScene.Typing,
                    "typing scene is an explicit settings selection");
                sleep.Value = work.Value;
                Check(!form.TryCollect(out result, out message) && message.Contains("回窝"), "invalid work interval is rejected");
                sleep.Value = DateTime.Today.AddHours(17);
                feeds.Text = "10:30，15:00,10:30";
                Check(form.TryCollect(out result, out message) && result.FeedTimes.Count == 2, "Chinese delimiters accepted and repeated feeding slots deduplicated");
                feeds.Text = "24:00";
                ((Button)form.AcceptButton).PerformClick();
                Check(saves == 0 && form.Visible && Field<Label>(form, "error").Text.Length > 0, "invalid time never invokes save and explains error");
                feeds.Text = "";
                Check(form.TryCollect(out result, out message) && result.FeedTimes.Count == 0, "blank feed list disables feeding reminders");
                feeds.Text = "11:00, 14:00";
                minutes.Value = 7;
                Field<ComboBox>(form, "visibility").SelectedIndex = (int)PetVisibility.Hidden;
                Field<CheckBox>(form, "bubbles").Checked = false;
                allowSave = false;
                ((Button)form.AcceptButton).PerformClick(); Drain();
                Check(form.Visible && !File.Exists(path), "failed persistence keeps settings window open");
                allowSave = true;
                ((Button)form.AcceptButton).PerformClick(); Drain();
                PetSettings saved = PetSettings.Load(path);
                Check(!form.Visible && saved.CompanionSeconds == 420 && saved.Visibility == PetVisibility.Hidden && !saved.ShowBubbles,
                    "save persists chosen options then hides settings window");
                Check(saved.Scene == PetScene.Typing && saved.Kind == PetKind.TabbyCat,
                    "typing scene and tabby appearance round trip through the settings dialog");
                Check(saved.FeedTimes.SequenceEqual(new[] { TimeSpan.FromHours(11), TimeSpan.FromHours(14) }), "custom feeding slots round trip");
                form.Open(saved); Drain();
                Check(scene.SelectedIndex == 1, "reopening settings restores typing scene");
                scene.SelectedIndex = 0;
                Check(form.TryCollect(out result, out message) && result.Scene == PetScene.Companion && saved.Scene == PetScene.Typing,
                    "return to companion scene is collected without mutating original settings");
                scene.SelectedIndex = 1;
                form.Size = form.MinimumSize; Drain();
                Check(form.Width <= Screen.FromControl(form).WorkingArea.Width, "settings fit work area at minimum size");
                foreach (Control field in new Control[] { feeds, work, sleep, minutes, scene, Field<ComboBox>(form, "visibility") })
                    Check(field.ClientSize.Height >= field.Font.Height && field.ClientSize.Width > 40,
                        "editable control fits high DPI font: " + field.AccessibleName);
                foreach (Button action in new[] { (Button)form.AcceptButton, (Button)form.CancelButton })
                {
                    Size required = TextRenderer.MeasureText(action.Text, action.Font);
                    Check(action.Width >= required.Width && action.Height >= required.Height, "settings action text fits: " + action.Text);
                    Check(form.ClientRectangle.Contains(form.RectangleToClient(action.RectangleToScreen(action.ClientRectangle))),
                        "settings actions remain visible at minimum size: " + action.Text);
                }
                using (Bitmap preview = new Bitmap(form.Width, form.Height))
                { form.DrawToBitmap(preview, new Rectangle(Point.Empty, preview.Size)); preview.Save(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pet-settings-preview.png")); }
                form.Close(); Drain();
                Check(!form.Visible && !form.IsDisposed, "closing settings preserves reusable window");
                form.AllowClose = true;
                form.Close();
                Check(form.IsDisposed, "application exit can dispose settings window");
            }
        }

        private static void VerifySettingsMigration(string root)
        {
            string path = Path.Combine(root, "scene-migration.json");
            var previous = new Dictionary<string, object> {
                { "Version", 1 }, { "Enabled", false }, { "Visibility", "WhenWeChat" },
                { "Kind", "BlackCat" }, { "WorkStart", "07:45" }, { "SleepStart", "18:10" },
                { "FeedTimes", new[] { "08:30", "16:20" } }, { "CompanionSeconds", 120 }, { "ShowBubbles", false }
            };
            var serializer = new JavaScriptSerializer();
            File.WriteAllText(path, serializer.Serialize(previous));
            PetSettings migrated = PetSettings.Load(path);
            Check(migrated.LoadError == null && migrated.Kind == PetKind.TabbyCat && migrated.Scene == PetScene.Companion,
                "old black-cat document migrates to tabby without enabling input monitoring");
            Check(!migrated.Enabled && migrated.Visibility == PetVisibility.WhenWeChat && !migrated.ShowBubbles &&
                migrated.WorkStart == new TimeSpan(7, 45, 0) && migrated.SleepStart == new TimeSpan(18, 10, 0) &&
                migrated.CompanionSeconds == 120 && migrated.FeedTimes.SequenceEqual(new[] { new TimeSpan(8, 30, 0), new TimeSpan(16, 20, 0) }),
                "legacy scene migration preserves visibility, schedule, feeding, duration and bubble preferences");
            foreach (string unsupported in new[] { "FutureScene", "999", "", null })
            {
                previous["Scene"] = unsupported;
                File.WriteAllText(path, serializer.Serialize(previous));
                PetSettings fallback = PetSettings.Load(path);
                Check(fallback.LoadError == null && fallback.Scene == PetScene.Companion &&
                    fallback.WorkStart == migrated.WorkStart && !fallback.Enabled,
                    "unknown or empty scene falls back safely without discarding other preferences");
            }
            migrated.Scene = PetScene.Typing;
            PetSettings copied = migrated.Copy();
            copied.FeedTimes.Clear();
            Check(copied.Scene == PetScene.Typing && copied.Kind == PetKind.TabbyCat && migrated.FeedTimes.Count == 2,
                "settings copy preserves scene and keeps mutable feeding collection independent");
            string error;
            Check(migrated.Save(path, out error), "migrated settings save successfully");
            PetSettings restored = PetSettings.Load(path);
            Check(restored.Scene == PetScene.Typing && restored.Kind == PetKind.TabbyCat && restored.WorkStart == migrated.WorkStart,
                "new scene survives save and reload with original schedule");
            string savedBytes = File.ReadAllText(path);
            migrated.Scene = (PetScene)99;
            Check(!migrated.Save(path, out error) && File.ReadAllText(path) == savedBytes,
                "unsupported in-memory scene is rejected without overwriting valid settings");
        }

        private static void VerifyVisibility()
        {
            var settings = new PetSettings();
            Check(!settings.Enabled && !PetDisplayPolicy.ShouldShow(settings, false, "notepad", false),
                "new installation keeps the desktop pet disabled");
            settings.Enabled = true;
            settings.Visibility = PetVisibility.WhenWeChat;
            Check(!PetDisplayPolicy.ShouldShow(settings, false, "notepad", false), "foreground-only mode hides outside WeChat");
            Check(PetDisplayPolicy.ShouldShow(settings, false, "Weixin", false) && PetDisplayPolicy.ShouldShow(settings, true, null, false),
                "foreground-only mode includes both WeChat and our panels");
            Check(PetDisplayPolicy.ShouldShow(settings, false, "notepad", true), "drag or menu keeps pet visible during foreground switch");
            settings.Visibility = PetVisibility.Hidden;
            Check(!PetDisplayPolicy.ShouldShow(settings, true, "Weixin", true), "explicit hide wins over open menu or foreground");
            settings.Visibility = PetVisibility.Always;
            settings.Enabled = false;
            Check(!PetDisplayPolicy.ShouldShow(settings, true, "Weixin", true), "disabled pet remains hidden even during interaction");
        }

        [STAThread]
        public static int Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "WechatPetUi-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                VerifySettingsMigration(root);
                VerifySettingsUi(root);
                VerifyVisibility();
                Console.WriteLine("Pet settings UI passed: " + assertions + " assertions; synthetic settings only.");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        }
    }
}

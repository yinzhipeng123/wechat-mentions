using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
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
                PetSettings result;
                string message;
                Check(form.TryCollect(out result, out message) && result.CompanionSeconds == 300 && result.FeedTimes.Count == 2,
                    "defaults are fully displayed in editable controls");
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
                Check(saved.FeedTimes.SequenceEqual(new[] { TimeSpan.FromHours(11), TimeSpan.FromHours(14) }), "custom feeding slots round trip");
                form.Open(saved); Drain();
                form.Size = form.MinimumSize; Drain();
                Check(form.Width <= Screen.FromControl(form).WorkingArea.Width, "settings fit work area at minimum size");
                foreach (Control field in new Control[] { feeds, work, sleep, minutes, Field<ComboBox>(form, "visibility") })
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

        private static void VerifyVisibility()
        {
            var settings = new PetSettings();
            Check(PetDisplayPolicy.ShouldShow(settings, false, "notepad", false), "new installation pet stays on desktop");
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

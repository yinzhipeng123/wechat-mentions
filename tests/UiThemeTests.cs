using System;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace WechatMentions
{
    // No real accounts or clipboard writes. The custom surfaces are rendered
    // at both baseline and high DPI, independently of the physical monitor.
    internal static class UiThemeTests
    {
        private static int assertions;

        private static void Check(bool value, string message)
        { assertions++; if (!value) throw new Exception(message); }

        private static Bitmap Paint(Control control, int dpi, string method)
        {
            Bitmap bitmap = new Bitmap(control.Width, control.Height);
            bitmap.SetResolution(dpi, dpi);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            using (PaintEventArgs args = new PaintEventArgs(graphics, control.ClientRectangle))
                control.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(control, new object[] { args });
            return bitmap;
        }

        private static void RunAt(int dpi)
        {
            float scale = dpi / 96F;
            using (Font body = WechatTheme.BodyFont())
            using (Form host = new Form { Font = body, BackColor = WechatTheme.Page, ShowInTaskbar = false, Opacity = 0 })
            using (RoundedButton button = new RoundedButton { Text = "保存宠物设置", AccessibleName = "保存宠物设置", Primary = true })
            using (RoundedPanel panel = new RoundedPanel { BackColor = WechatTheme.CardSoft })
            using (CatTitleLabel heading = new CatTitleLabel { Text = "沟通助手", AutoSize = true })
            {
                host.Controls.Add(button);
                host.Controls.Add(panel);
                host.Controls.Add(heading);
                button.Size = new Size((int)(180 * scale), (int)(42 * scale));
                panel.Size = new Size((int)(260 * scale), (int)(100 * scale));
                host.Show();
                Application.DoEvents();
                int clicks = 0;
                button.Click += delegate { clicks++; };
                button.PerformClick();
                Check(clicks == 1, "rounded button retains native click behavior");
                Check(button.TabStop && button.AccessibleName == "保存宠物设置", "rounded button retains keyboard focus and accessible name");
                using (Bitmap image = Paint(button, dpi, "OnPaint"))
                {
                    Check(image.GetPixel(0, 0).ToArgb() == WechatTheme.Page.ToArgb(), "button rounded corner exposes parent at DPI " + dpi);
                    Check(image.GetPixel(button.Width / 2, 4).ToArgb() == WechatTheme.Primary.ToArgb(), "primary button has consistent fill at DPI " + dpi);
                }
                button.Enabled = false;
                button.PerformClick();
                Check(clicks == 1, "disabled rounded button cannot execute action");
                using (Bitmap image = Paint(button, dpi, "OnPaint"))
                    Check(image.GetPixel(button.Width / 2, 4).ToArgb() != WechatTheme.Primary.ToArgb(), "disabled action has distinct fill");
                using (Bitmap image = Paint(panel, dpi, "OnPaintBackground"))
                {
                    Check(image.GetPixel(0, 0).ToArgb() == WechatTheme.Page.ToArgb(), "card rounded corner exposes parent at DPI " + dpi);
                    Check(image.GetPixel(panel.Width / 2, panel.Height / 2).ToArgb() == WechatTheme.CardSoft.ToArgb(), "card background fills content at DPI " + dpi);
                    Check(panel.Region == null, "card does not clip child or scrolling regions");
                }
                UiCopy.AttachTextControls(host);
                Check(heading.Text == "沟通助手" && heading.ContextMenuStrip != null,
                    "decorated heading retains original text and copy menu");
                Check(heading.GetPreferredSize(Size.Empty).Width > TextRenderer.MeasureText(heading.Text, heading.Font).Width,
                    "heading reserves room for badge without hiding text");
                host.Close();
            }
        }

        [STAThread]
        private static int Main()
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                RunAt(96);
                RunAt(144);
                Console.WriteLine("PASS: " + assertions + " theme assertions (96/144 DPI paint, native actions, copyable headings).");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
    }
}

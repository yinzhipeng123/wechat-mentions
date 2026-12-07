using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WechatMentions
{
    // Standalone documentation renderer. Never launch Program or a real reader.
    // Every account, person, conversation, timestamp, message and file below is fictional.
    internal static class DemoScreenshots
    {
        private const string AccountId = "demo_account_work";
        private const string AccountName = "小林 · 演示账号";
        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 18, 18, 0, 0, TimeSpan.FromHours(8));
        private static readonly string[] People = { "周星河", "许知夏", "苏青禾", "顾云舟", "宋向阳", "陆初晴", "唐书言", "季远山" };
        private static readonly string[] Rooms = { "春芽项目协作群", "设计讨论室", "产品体验小组", "周末徒步小队", "读书分享会" };

        private static List<AccountOption> Accounts()
        {
            return new List<AccountOption> {
                new AccountOption { Id = AccountId, Label = AccountName },
                new AccountOption { Id = "demo_account_personal", Label = "小林 · 生活演示账号" }
            };
        }

        private static IEnumerable<Control> Descendants(Control parent)
        {
            foreach (Control child in parent.Controls)
            { yield return child; foreach (Control nested in Descendants(child)) yield return nested; }
        }

        private static T Field<T>(object value, string name)
        { return (T)value.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(value); }

        private static void Drain()
        { for (int index = 0; index < 8; index++) Application.DoEvents(); }

        private static void Prepare(Form form, Size size)
        {
            form.ShowInTaskbar = false;
            form.Opacity = 0;
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(0, 0);
            form.Show();
            form.ClientSize = size;
            foreach (DateTimePicker date in Descendants(form).OfType<DateTimePicker>())
            { date.Value = Now.LocalDateTime.Date; date.Checked = false; }
            Drain();
        }

        private static void Save(Form form, string path)
        {
            form.Text += " · 演示数据";
            foreach (ScrollableControl scroll in Descendants(form).OfType<ScrollableControl>().Where(item => item.AutoScroll))
                scroll.AutoScrollPosition = Point.Empty;
            form.Refresh();
            Drain();
            // Draw only our form, never capture pixels from the user's desktop.
            using (var raw = new Bitmap(form.Width, form.Height))
            using (var output = new Bitmap(form.ClientSize.Width, form.ClientSize.Height + 64))
            {
                form.DrawToBitmap(raw, new Rectangle(Point.Empty, raw.Size));
                using (Graphics graphics = Graphics.FromImage(output))
                using (var brush = new SolidBrush(WechatTheme.Primary))
                using (var font = new Font("Microsoft YaHei UI", 18F, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    graphics.Clear(Color.White);
                    graphics.FillRectangle(brush, 0, 0, output.Width, 64);
                    graphics.DrawString("演示数据 · 所有人物、账号、群聊、消息与文件均为虚构", font, Brushes.White, new PointF(24, 20));
                    Point client = form.PointToScreen(Point.Empty) - new Size(form.Location);
                    graphics.DrawImage(raw, new Rectangle(0, 64, form.ClientSize.Width, form.ClientSize.Height),
                        new Rectangle(client, form.ClientSize), GraphicsUnit.Pixel);
                }
                output.Save(path, ImageFormat.Png);
            }
            Console.WriteLine("Created fictional-data screenshot: " + path);
        }

        private static void History(string directory)
        {
            string[] messages = {
                "@小林 请确认一下春芽项目的演示日程，周五下午方便吗？",
                "@小林 新版界面草图整理好了，有空帮忙看看配色。",
                "@小林 体验反馈已整理成表格，麻烦补充你的建议。",
                "@小林 周末集合地点改到东门，记得带上水和帽子。",
                "@小林 下次读书分享想听你推荐一本书。",
                "@小林 示例预算已更新，请确认活动物料的数量。",
                "@小林 会议纪要已上传，需要调整的地方告诉我。",
                "@小林 体验活动的照片收到了吗？可以挑几张做展示。"
            };
            var result = new HistoryResult {
                AccountId = AccountId, AccountName = AccountName, Complete = true, ReadState = "ready",
                FilesRead = 1, FilesTotal = 1,
                DirectCount = messages.Length, UnknownCount = 180, ScannedCount = 286,
                Summary = "已确认直接 @我 8 条，@所有人 0 条；扫描 286 条群消息。\r\n"
                    + "仅显示已确认的 @消息；部分消息缺少可识别的 @标识，无法判断是否提及你。\r\n"
                    + "仅覆盖当前电脑保存且可读取的历史。",
                ReadDetails = "演示数据 · 以下人物、账号与统计均为虚构。\r\n"
                    + "扫描群消息：286 条\r\n已确认直接 @我：8 条\r\n已确认 @所有人：0 条\r\n"
                    + "无法判断提及对象：180 条\r\n已读/目标消息分库：1/1\r\n结果时间：2026-11-18 18:00:00\r\n"
                    + "本次读取异常：无\r\n"
                    + "无法判断的消息可能包含普通群消息，不代表遗漏同等数量的 @消息；仅凭此数量无法判断实际遗漏多少条。\r\n"
                    + "直接提及与所有人提及可能重叠，不能相加为互异消息总数。\r\n仅覆盖当前电脑保存且可读取的历史。",
                Coverage = "演示范围：1 个消息分库 · 5 个群聊\n2026-11-17 至 2026-11-18", LastSuccess = "2026-11-18 18:00:00",
                ReplyCoverage = "演示数据；只展示界面功能，不代表真实聊天记录。",
                Records = messages.Select((body, index) => new HistoryRecord {
                    Id = (index + 1).ToString("x64"), IdentityType = "server", IdentityScope = new string('a', 64), IdentityFingerprint = new string('b', 64),
                    GroupId = "demo_room_" + index % Rooms.Length, GroupName = Rooms[index % Rooms.Length],
                    SenderId = "demo_person_" + index, SenderName = People[index], MentionType = "direct", Body = body,
                    Timestamp = Now.AddMinutes(-30 - index * 37).ToUnixTimeSeconds(),
                    ReplyEvidence = index % 3 == 1 ? "subsequent-self-message" : "none",
                    ReplyTime = index % 3 == 1 ? (long?)Now.AddMinutes(-10 - index * 37).ToUnixTimeSeconds() : null,
                    ManuallyReplied = index % 3 == 2
                }).ToList()
            };
            using (var form = new HistoryForm(delegate { throw new InvalidOperationException("Links are disabled in the renderer."); }))
            {
                form.AllowClose = true;
                form.SetAccounts(Accounts(), AccountId);
                form.SetHistory(result);
                form.SetStatus(SourceStatus.FromResult(result, "4.2.0.53"));
                Prepare(form, new Size(1800, 1180));
                Save(form, Path.Combine(directory, "history-main-demo.png"));
                form.Close();
            }
        }

        private sealed class DemoCommunicationWorker : ICommunicationWorker
        {
            public Task<CommunicationResult> ReadAsync(AccountOption account, Action<string> progress)
            {
                double[] hours = { 178, 80, 54, 28, 18, 9, 3, 0.75 };
                return Task.FromResult(new CommunicationResult {
                    accountId = AccountId, accountName = AccountName, readAt = Now.ToUnixTimeSeconds(),
                    coverage = new CommunicationCoverage { complete = true, filesRead = 1, filesTotal = 1, conversations = 8, scanned = 286 },
                    failures = new List<CommunicationFailure>(),
                    records = People.Select((person, index) => new CommunicationRecord {
                        conversationId = "demo_private_" + index, peerId = "demo_person_" + index, peerName = person,
                        pendingSince = Now.AddHours(-hours[index]).ToUnixTimeSeconds(),
                        lastIncomingAt = Now.AddHours(-hours[index] + (index < 3 ? 2 : 0)).ToUnixTimeSeconds(),
                        lastOutgoingAt = Now.AddHours(-hours[index] - 24).ToUnixTimeSeconds(), state = "pending"
                    }).ToList()
                });
            }
            public void Cancel() { }
            public void Dispose() { }
        }

        private static void Communication(string directory)
        {
            using (var form = new CommunicationForm(delegate { return new DemoCommunicationWorker(); }, delegate { return Now; }))
            {
                form.AllowClose = true;
                form.SetLocalAccounts(Accounts());
                Prepare(form, new Size(1740, 950));
                Field<Button>(form, "refresh").PerformClick();
                Drain();
                Field<Label>(form, "status").Text = "演示统计已完成。以下联系人和时间均为虚构。";
                Save(form, Path.Combine(directory, "communication-top-demo.png"));
                form.Close();
            }
        }

        private static BackupPage BackupRows()
        {
            string[] filenames = { "春芽项目计划.docx", "界面草图.png", "体验反馈汇总.xlsx", "周末合照.jpg", "读书分享提纲.pdf", "活动预算示例.xlsx", "会议纪要.pdf", "活动照片.jpg" };
            return new BackupPage {
                page = 1, pages = 1, total = filenames.Length, page_size = 100, failures = new List<object>(),
                records = filenames.Select((filename, index) => new BackupRecord {
                    event_id = "demo_event_" + index, account_id = AccountId, account_name = "小林（演示）",
                    conversation_id = "demo_room_" + index % Rooms.Length, conversation_name = Rooms[index % Rooms.Length],
                    sender_id = "demo_person_" + index, sender_name = index % 2 == 0 ? People[index] : "小林（演示）",
                    recipient_name = Rooms[index % Rooms.Length], direction = index % 2 == 0 ? "received" : "sent",
                    timestamp = Now.AddMinutes(-20 - 40 * index).ToUnixTimeSeconds(), original_name = filename,
                    kind = filename.EndsWith(".jpg") || filename.EndsWith(".png") ? "photo" : "file",
                    quality = index == 7 ? "preview" : "original", status = index == 7 ? "preview_only" : "backed_up",
                    relative_path = index == 7 ? null : "演示账号/2026-11/" + Rooms[index % Rooms.Length] + "/" + filename,
                    preview_path = index == 7 ? "演示账号/2026-11/预览/活动照片.jpg" : null,
                    size = 246800 + index * 3500, backup_time = Now.AddMinutes(-10).ToUnixTimeSeconds(),
                    sha256 = index == 7 ? null : new string('0', 64)
                }).ToList()
            };
        }

        private static Task<BackupResponse> BackupResponseFor(Dictionary<string, object> request)
        {
            string action = (string)request["action"];
            if (action == "backup_catalog")
                return Task.FromResult(new BackupResponse {
                    accounts = new List<BackupAccount> { new BackupAccount { account_id = AccountId, account_name = "小林（演示）" } },
                    conversations = Rooms.Select((room, index) => new BackupConversation { account_id = AccountId, conversation_id = "demo_room_" + index, conversation_name = room }).ToList()
                });
            if (action == "backup_query") return Task.FromResult(new BackupResponse { page = BackupRows(), failures = new List<object>() });
            throw new InvalidOperationException("The documentation renderer does not perform backup operations.");
        }

        private static void Backup(string directory)
        {
            var settings = new BackupSettings { Root = @"D:\DemoBackup", Enabled = true, AccountsConfigured = true, AccountIds = new List<string> { AccountId } };
            using (var form = new BackupForm(settings, BackupResponseFor))
            {
                form.AllowClose = true;
                form.SetLocalAccounts(Accounts());
                Prepare(form, new Size(1980, 1250));
                form.OpenFor(AccountId);
                form.ShowSchedule(new[] { new BackupAccountStatus { AccountId = AccountId, Label = "小林（演示）", Detail = "已备份 7 项，待取得完整照片 1 项 · 虚构演示清单", LastChecked = Now.LocalDateTime } }, false, Now.LocalDateTime.AddSeconds(60));
                // Keep the data-driven production layout; use extra height for all rows and details.
                Field<SplitContainer>(form, "controlSplit").SplitterDistance = 550;
                Field<SplitContainer>(form, "detailSplit").SplitterDistance = 400;
                Field<TextBox>(form, "rootPath").SelectionLength = 0;
                Field<BackupColumnFilterGrid>(form, "grid").Focus();
                Drain();
                Save(form, Path.Combine(directory, "backup-list-demo.png"));
                form.Close();
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                if (args.Length != 1) throw new ArgumentException("Provide an output directory.");
                string directory = Path.GetFullPath(args[0]);
                Directory.CreateDirectory(directory);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                History(directory);
                Communication(directory);
                Backup(directory);
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
    }
}

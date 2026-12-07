using System;
using System.Collections.Generic;
using System.Linq;

namespace WechatMentions
{
    internal sealed class AccountOption
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public string Folder { get; set; }
        public override string ToString() { return String.IsNullOrEmpty(Label) ? Id : Label; }
    }

    internal sealed class AccountCatalog
    {
        public List<AccountOption> Accounts { get; set; }
        public string DefaultAccountId { get; set; }
    }

    internal sealed class HistoryRecord
    {
        public string Id { get; set; }
        public string GroupId { get; set; }
        public string GroupName { get; set; }
        public string SenderId { get; set; }
        public string SenderName { get; set; }
        public string Body { get; set; }
        public string MentionType { get; set; }
        public long Timestamp { get; set; }
        public string IdentityType { get; set; }
        public string IdentityScope { get; set; }
        public string IdentityFingerprint { get; set; }
        public string ReplyEvidence { get; set; }
        public long? ReplyTime { get; set; }
        public bool ManuallyReplied { get; set; }
        public string ManualMarkedAt { get; set; }
        public string ReplyState
        {
            get { return ManuallyReplied ? "manual" : ReplyTime.HasValue && ReplyTime.Value > Timestamp && ReplyEvidence == "subsequent-self-message" ? "automatic" : "unseen"; }
        }
        public string ReplyLabel
        {
            get { return ReplyState == "manual" ? "手动标记，我已回复" : ReplyState == "automatic" ? "我已回复" : "未见群内回复"; }
        }
    }

    internal sealed class HistoryResult
    {
        public List<HistoryRecord> Records { get; set; }
        public string AccountId { get; set; }
        public string AccountName { get; set; }
        public string Coverage { get; set; }
        public string LastSuccess { get; set; }
        public string Summary { get; set; }
        // Execution completion only; does not promise complete mention evidence or all-device history.
        public bool Complete { get; set; }
        public string ReadState { get; set; }
        public int FilesRead { get; set; }
        public int FilesTotal { get; set; }
        public string ReadDetails { get; set; }
        public int DirectCount { get; set; }
        public int AllCount { get; set; }
        public int UnknownCount { get; set; }
        public int ScannedCount { get; set; }
        public int SourcePid { get; set; }
        public string ReplyCoverage { get; set; }
    }

    internal sealed class ReplyMarkEventArgs : EventArgs
    {
        public string AccountId { get; set; }
        public HistoryRecord Record { get; set; }
        public int Generation { get; set; }
        public bool Marked { get; set; }
    }

    internal static class HistoryFilter
    {
        public static List<HistoryRecord> Filter(IEnumerable<HistoryRecord> records, string groupId,
            DateTime? start, DateTime? end, bool includeAll)
        {
            return Filter(records, groupId, start, end, includeAll, "all");
        }

        public static List<HistoryRecord> Filter(IEnumerable<HistoryRecord> records, string groupId,
            DateTime? start, DateTime? end, bool includeAll, string replyState)
        {
            return records.Where(record =>
            {
                if (!(record.MentionType == "direct" || record.MentionType == "direct+all" ||
                    (includeAll && record.MentionType == "all"))) return false;
                if (!string.IsNullOrEmpty(groupId) && record.GroupId != groupId) return false;
                if (!String.IsNullOrEmpty(replyState) && replyState != "all" && record.ReplyState != replyState) return false;
                DateTime local = DateTimeOffset.FromUnixTimeSeconds(record.Timestamp).LocalDateTime;
                if (start.HasValue && local.Date < start.Value.Date) return false;
                if (end.HasValue && local.Date > end.Value.Date) return false;
                return true;
            }).OrderByDescending(record => record.Timestamp)
              .ThenBy(record => record.GroupId, StringComparer.Ordinal)
              .ThenBy(record => record.Id, StringComparer.Ordinal).ToList();
        }
    }
}

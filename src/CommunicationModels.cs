using System;
using System.Collections.Generic;
using System.Linq;

namespace WechatMentions
{
    // This is the private reader's summary contract. No message bodies are returned.
    internal sealed class CommunicationResult
    {
        public string accountId { get; set; }
        public string accountName { get; set; }
        public int sourcePid { get; set; }
        public long readAt { get; set; }
        public List<CommunicationRecord> records { get; set; }
        public CommunicationCoverage coverage { get; set; }
        public List<CommunicationFailure> failures { get; set; }
    }

    internal sealed class CommunicationRecord
    {
        public string conversationId { get; set; }
        public string peerId { get; set; }
        public string peerName { get; set; }
        public long? pendingSince { get; set; }
        public long? lastIncomingAt { get; set; }
        public long? lastOutgoingAt { get; set; }
        public string state { get; set; }
        public string reason { get; set; }
    }

    internal sealed class CommunicationCoverage
    {
        public bool complete { get; set; }
        public int filesRead { get; set; }
        public int filesTotal { get; set; }
        public int unknownConversations { get; set; }
        public int unknownMessages { get; set; }
        public int conflicts { get; set; }
        public bool limitReached { get; set; }
        public int scanned { get; set; }
        public int conversations { get; set; }
        public int excludedConversations { get; set; }
        public int missingNames { get; set; }
    }

    internal sealed class CommunicationFailure
    {
        public string code { get; set; }
        public string shard { get; set; }
    }

    internal static class CommunicationText
    {
        private const long LastUnixSecond = 253402300799;

        public static bool ValidTime(long? value)
        { return value.HasValue && value.Value >= 0 && value.Value <= LastUnixSecond; }

        public static string Name(CommunicationRecord record)
        {
            return !String.IsNullOrWhiteSpace(record.peerName) ? record.peerName :
                !String.IsNullOrEmpty(record.peerId) ? record.peerId + "（名称未知）" : "联系人名称未知";
        }

        public static string Time(long? value)
        {
            if (!ValidTime(value)) return "时间未知";
            try { return DateTimeOffset.FromUnixTimeSeconds(value.Value).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"); }
            catch (ArgumentOutOfRangeException) { return "时间需核实"; }
        }

        public static bool HasInvalidTime(CommunicationRecord record, DateTimeOffset now)
        {
            long stamp = now.ToUnixTimeSeconds();
            return !ValidTime(record.pendingSince) || !ValidTime(record.lastIncomingAt)
                || record.pendingSince.Value > stamp || record.lastIncomingAt.Value > stamp
                || record.pendingSince.Value > record.lastIncomingAt.Value
                || (record.lastOutgoingAt.HasValue && (!ValidTime(record.lastOutgoingAt)
                    || record.lastOutgoingAt.Value > stamp || record.lastOutgoingAt.Value >= record.pendingSince.Value));
        }

        public static string State(CommunicationRecord record, DateTimeOffset now)
        { return record != null && record.state == "pending" && !HasInvalidTime(record, now) ? "pending" : "needs_review"; }

        public static string Duration(long? since, DateTimeOffset now)
        {
            if (!ValidTime(since) || since.Value > now.ToUnixTimeSeconds()) return "时间需核实";
            long seconds = now.ToUnixTimeSeconds() - since.Value;
            if (seconds < 60) return "不足1分钟未回复";
            if (seconds < 3600) return (seconds / 60).ToString() + "分钟未回复";
            long hours = seconds / 3600;
            if (hours < 24) return hours.ToString() + "个小时未回复";
            return (hours / 24).ToString() + "天" + (hours % 24).ToString() + "个小时未回复";
        }

        public static List<CommunicationRecord> Filter(IEnumerable<CommunicationRecord> records, string search, string state, DateTimeOffset now)
        {
            string needle = (search ?? "").Trim();
            string desiredState = state == "needs_review" ? "needs_review" : "pending";
            return (records ?? Enumerable.Empty<CommunicationRecord>()).Where(record => record != null
                && State(record, now) == desiredState
                && (needle.Length == 0 || Name(record).IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0
                    || (record.peerId ?? "").IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0))
                // All rows use the same now; ascending start time is exact descending elapsed seconds.
                .OrderBy(record => ValidTime(record.pendingSince) ? record.pendingSince.Value : Int64.MaxValue)
                .ThenBy(record => record.peerId, StringComparer.Ordinal)
                .ThenBy(record => record.conversationId, StringComparer.Ordinal).ToList();
        }

        public static string Reason(CommunicationRecord record, DateTimeOffset now)
        {
            if (record == null) return "选择联系人可查看本轮统计依据。";
            if (State(record, now) == "pending")
                return "等待从本轮第一条来信开始；后来追问不重置。仅反映最近统计时本机可读范围，消息变化需点击刷新。";
            string reason = record.reason ?? "";
            if (reason.StartsWith("COMMUNICATION_", StringComparison.Ordinal)) reason = reason.Substring("COMMUNICATION_".Length);
            switch (reason)
            {
                case "SAME_SECOND": case "SAME_SECOND_UNCERTAIN": case "same-second-uncertain":
                    return "需核实：同一秒有收发消息，无法确认先后顺序。";
                case "MESSAGE_IDENTITY_CONFLICT": case "IDENTITY_CONFLICT":
                    return "需核实：重复消息的来源信息存在冲突，无法确定本轮回复状态。";
                case "FUTURE_TIME": case "MESSAGE_TIME_INVALID": case "TIME_INVALID":
                    return "需核实：消息时间异常，无法计算可靠的等待时长。";
                case "SENDER_UNKNOWN":
                    return "需核实：消息发送人尚未确认，无法确定收发方向与本轮回复状态。";
                case "UNKNOWN_MESSAGE_TYPE": case "UNKNOWN_SEND_STATE": case "UNVERIFIED_SELF_MESSAGE": case "MESSAGE_UNVERIFIED":
                    return "需核实：存在类型或发送状态尚未确认的消息，可能影响本轮回复判定。";
                default:
                    if (HasInvalidTime(record, now)) return "需核实：等待起点、消息时间或收发先后不完整或异常，未加入正常 TOP。";
                    return "需核实：存在尚未确认的消息来源、类型或收发状态，未加入正常 TOP。";
            }
        }

        public static string Coverage(CommunicationResult result)
        {
            if (result == null || result.coverage == null) return "来源覆盖：尚未读取。未读取不等于没有待回复联系人。";
            CommunicationCoverage coverage = result.coverage;
            bool complete = coverage.complete && coverage.filesTotal > 0 && coverage.filesRead == coverage.filesTotal
                && !coverage.limitReached && (result.failures == null || result.failures.Count == 0);
            string text = "来源覆盖：" + (complete ? "本次可读分库已检查" : "部分结果") + " · 消息分库 "
                + coverage.filesRead + "/" + coverage.filesTotal + " · 私聊 " + coverage.conversations.ToString("N0")
                + " 个 · 扫描 " + coverage.scanned.ToString("N0") + " 条。仅代表本机当前保存且可读取的历史。";
            if (coverage.unknownConversations > 0) text += " " + coverage.unknownConversations.ToString("N0") + " 个会话类别未确认。";
            if (coverage.unknownMessages > 0) text += " " + coverage.unknownMessages.ToString("N0") + " 条消息状态未确认。";
            if (coverage.conflicts > 0) text += " " + coverage.conflicts.ToString("N0") + " 项身份冲突。";
            if (coverage.missingNames > 0) text += " " + coverage.missingNames.ToString("N0") + " 位联系人名称未取得，使用账号标识显示。";
            if (coverage.limitReached) text += " 已达到读取上限，排行不完整。";
            if (result.failures != null && result.failures.Count > 0) text += " 有 " + result.failures.Count + " 项来源未能读取。";
            return text;
        }
    }
}

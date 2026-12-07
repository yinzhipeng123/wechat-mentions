using System;
using System.Collections.Generic;
using System.Reflection;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    internal static class HistoryStatusTests
    {
        private static int assertions;
        private static readonly Type DataType = typeof(HistoryWorker).GetNestedType("WorkerData", BindingFlags.NonPublic);
        private static readonly MethodInfo Convert = typeof(HistoryWorker).GetMethod("ConvertResult", BindingFlags.Static | BindingFlags.NonPublic);
        private static void Check(bool condition, string message)
        { assertions++; if (!condition) throw new Exception("FAILED: " + message); }

        private static Dictionary<string, object> Data()
        {
            return new Dictionary<string, object> {
                { "accountId", "synthetic-status-account" }, { "sourcePid", 123 },
                { "records", new object[0] }, { "groups", new object[0] }, { "failures", new object[0] },
                { "counts", new Dictionary<string, object> { { "direct", 0 }, { "all", 0 }, { "scanned", 286 }, { "unknown", 180 }, { "groupsScanned", 3 } } },
                { "complete", true }, { "filesRead", 2 }, { "filesTotal", 2 }, { "readAt", "2026-12-05 09:00:00" }
            };
        }

        private static object Failure(string code, string shard)
        { return new Dictionary<string, object> { { "code", code }, { "shard", shard } }; }

        private static HistoryResult Read(Dictionary<string, object> data)
        {
            var serializer = new JavaScriptSerializer();
            try { return (HistoryResult)Convert.Invoke(null, new[] { serializer.Deserialize(serializer.Serialize(data), DataType) }); }
            catch (TargetInvocationException error) { throw error.InnerException; }
        }

        private static void Rejected(Dictionary<string, object> data, string code)
        {
            bool rejected = false;
            try { Read(data); } catch (ReaderException error) { rejected = error.Code == code; }
            Check(rejected, "rejects result with " + code);
        }

        private static int Main()
        {
            try
            {
                var data = Data();
                HistoryResult result = Read(data);
                Check(result.Complete && result.ReadState == "ready", "unknown metadata alone is a completed successful read");
                Check(result.UnknownCount == 180 && result.Records.Count == 0, "unknown count remains distinct and excluded from results");
                Check(result.Summary.Contains("仅显示已确认") && result.Summary.Contains("无法判断是否提及你")
                    && result.Summary.Contains("仅覆盖当前电脑保存且可读取的历史"), "neutral evidence caveat and local scope remain visible");
                Check(!result.Summary.Contains("结果不完整") && !result.Summary.Contains("失败"), "unknown-only read does not claim failure");
                Check(result.ReadDetails.Contains("不代表遗漏了同等数量")
                    && result.ReadDetails.Contains("无法判断实际漏掉多少条"), "details do not equate unknown records with missing mentions");
                Check(result.ReadDetails.Contains("可能在同一条消息中重叠") && result.ReadDetails.Contains("结果时间（本机）：2026-12-05 09:00:00"), "overlap and original result time explained");
                SourceStatus status = SourceStatus.FromResult(result, "synthetic-version");
                Check(status.State == "ready" && status.ReadDetails == result.ReadDetails && status.LastSuccess == result.LastSuccess
                    && !status.RetainsPreviousResult && !status.IsRefreshing, "result factory preserves original batch and ready state");
                Check(SourceStatus.Unavailable("synthetic-version", true).State == "idle", "probe without read is idle");
                Check(SourceStatus.FromResult(new HistoryResult { Complete = true }, "synthetic-version").State == "unavailable", "legacy completion flag alone cannot claim successful execution");

                data = Data(); ((Dictionary<string, object>)data["counts"])["unknown"] = 0;
                result = Read(data); Check(result.Complete && result.ReadState == "ready", "zero unknown is also successful when execution complete");
                data["filesRead"] = 1;
                result = Read(data); Check(!result.Complete && result.ReadState == "partial", "missing shard remains partial even unknown zero");
                data = Data(); data["complete"] = false;
                result = Read(data); Check(!result.Complete && result.ReadState == "partial" && result.ReadDetails.Contains("具体缺口未知"), "unexplained incomplete flag cannot become success");
                data = Data(); data["filesRead"] = 0; Rejected(data, "SOURCE_SCOPE_UNKNOWN");
                data = Data(); data["filesTotal"] = 0; Rejected(data, "SOURCE_SCOPE_UNKNOWN");
                data = Data(); data.Remove("filesTotal"); Rejected(data, "SOURCE_SCOPE_UNKNOWN");
                data = Data(); data["filesRead"] = 3; Rejected(data, "SOURCE_SCOPE_UNKNOWN");
                data = Data(); data["accountId"] = ""; Rejected(data, "INVALID_RESULT");

                foreach (string shard in new[] { "contact", "contact.db" })
                {
                    data = Data(); data["complete"] = false; data["failures"] = new[] { Failure("SNAPSHOT_FAILED", shard) };
                    result = Read(data);
                    Check(result.ReadState == "auxiliary" && !result.Complete && result.Summary.Contains("辅助信息"), "contact snapshot failure is auxiliary: " + shard);
                    Check(result.ReadDetails.Contains("联系人辅助信息"), "contact failure retains explicit detail");
                }
                data = Data(); data["complete"] = false; data["failures"] = new[] { Failure("CONTACT_READ_FAILED", "contact.db") };
                result = Read(data); Check(result.ReadState == "auxiliary" && result.ReadDetails.Contains("联系人名称读取失败"), "name-query failure not misclassified as message scan failure");
                data["filesRead"] = 1; result = Read(data); Check(result.ReadState == "partial", "message scope failure takes precedence over auxiliary-only label");

                foreach (string code in new[] { "RESULT_LIMIT_REACHED", "BODY_LIMIT_REACHED", "SCAN_LIMIT_REACHED", "MEMORY_LIMIT_REACHED", "MESSAGE_LIMIT_REACHED" })
                {
                    data = Data(); data["complete"] = false; data["failures"] = new[] { Failure(code, "message_0.db") };
                    result = Read(data);
                    Check(result.ReadState == "limit" && !result.Complete && result.ReadDetails.Contains("上限"), "limit classified explicitly: " + code);
                    Check(!result.Summary.Contains("可重试") && !result.Summary.Contains("刷新即可"), "limits do not promise refresh can remove them");
                }
                data = Data(); data["complete"] = false; data["failures"] = new[] { Failure("SHARD_READ_FAILED", "message_0.db") };
                result = Read(data); Check(result.ReadState == "partial" && result.ReadDetails.Contains("message_0.db"), "scan failure stays partial even all snapshots obtained");
                data["failures"] = new[] { Failure("BODY_LIMIT_REACHED", "message_0.db"), Failure("SHARD_READ_FAILED", "message_1.db") };
                result = Read(data); Check(result.ReadState == "limit" && result.ReadDetails.Contains("SHARD_READ_FAILED"), "multiple causes all retained when limit is primary");
                data = Data(); data["complete"] = false; data["failures"] = new[] { Failure("CANCELLED", "message_0.db") }; Rejected(data, "CANCELLED");
                data = Data(); data["complete"] = false; data["failures"] = new[] { Failure("SHARD_READ_FAILED", "message_0.db"), Failure("SHARD_READ_FAILED", "message_1.db") };
                ((Dictionary<string, object>)data["counts"])["scanned"] = 0; Rejected(data, "READ_FAILED");
                data = Data(); ((Dictionary<string, object>)data["counts"])["scanned"] = 0; ((Dictionary<string, object>)data["counts"])["unknown"] = 0;
                Check(Read(data).ReadState == "ready", "legitimately empty groups are a completed empty read");
                data = Data(); data["complete"] = false; data["failures"] = new[] { Failure("private message", "C:\\private\\name.db") };
                result = Read(data); Check(result.ReadState == "partial" && !result.ReadDetails.Contains("private") && !result.ReadDetails.Contains("name.db"), "unknown failure data cannot leak arbitrary text or paths");
                Console.WriteLine("History status tests passed: " + assertions + " assertions; synthetic data only.");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
    }
}

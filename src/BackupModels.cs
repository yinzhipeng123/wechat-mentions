using System;
using System.Collections.Generic;

namespace WechatMentions
{
    internal sealed class BackupAccount
    {
        public string account_id { get; set; }
        public string account_name { get; set; }
        public override string ToString() { return (String.IsNullOrEmpty(account_name) ? account_id : account_name) + "（" + account_id + "）"; }
    }

    internal sealed class BackupRecord
    {
        public string event_id { get; set; }
        public string account_id { get; set; }
        public string account_name { get; set; }
        public string conversation_id { get; set; }
        public string conversation_name { get; set; }
        public string conversation_type { get; set; }
        public string sender_id { get; set; }
        public string sender_name { get; set; }
        public string recipient_id { get; set; }
        public string recipient_name { get; set; }
        public string direction { get; set; }
        public long? timestamp { get; set; }
        public string original_name { get; set; }
        public string kind { get; set; }
        public string quality { get; set; }
        public string status { get; set; }
        public string error_code { get; set; }
        public string relative_path { get; set; }
        public string preview_path { get; set; }
        public long? size { get; set; }
        public string sha256 { get; set; }
        public long? backup_time { get; set; }
    }

    internal sealed class BackupPage
    {
        public List<BackupRecord> records { get; set; }
        public int total { get; set; }
        public int page { get; set; }
        public int page_size { get; set; }
        public int pages { get; set; }
        public List<object> failures { get; set; }
    }

    internal sealed class BackupSummary
    {
        public string accountId { get; set; }
        public int sourcePid { get; set; }
        public int scanned { get; set; }
        public int backedUp { get; set; }
        public int pending { get; set; }
        public int failed { get; set; }
        public int filesRead { get; set; }
        public int filesTotal { get; set; }
        public bool sourceComplete { get; set; }
        public bool usedCache { get; set; }
        public string readAt { get; set; }
        public int @checked { get; set; }
        public int available { get; set; }
        public int missing { get; set; }
        public int modified { get; set; }
    }

    internal sealed class BackupResponse
    {
        public string type { get; set; }
        public string code { get; set; }
        public string stage { get; set; }
        public int current { get; set; }
        public int total { get; set; }
        public BackupPage page { get; set; }
        public List<BackupAccount> accounts { get; set; }
        public List<BackupConversation> conversations { get; set; }
        public BackupSummary summary { get; set; }
        public string exportPath { get; set; }
        public int exportedCount { get; set; }
        public string directory { get; set; }
        public List<object> failures { get; set; }
    }

    internal static class BackupText
    {
        public static string Status(string value)
        {
            switch (value)
            {
                case "discovered": return "已发现";
                case "pending": case "waiting_download": return "等待本机下载";
                case "missing": case "source_missing": return "本机副本缺失";
                case "preview_only": return "仅有缩略图";
                case "unsupported": return "格式不支持";
                case "ambiguous": return "来源关联不明";
                case "copying": return "正在保存";
                case "backed_up": return "已备份";
                case "failed": return "备份失败";
                case "target_missing": return "备份文件缺失";
                case "target_modified": case "conflict": return "备份文件已改动";
                case "cancelled": return "已暂停，等待继续";
                default: return "状态未知";
            }
        }
        public static string Quality(string value)
        {
            switch (value)
            {
                case "original": return "消息原件";
                case "complete-compressed": case "complete_compressed": return "完整压缩图片";
                case "preview": return "缩略图";
                default: return "未取得完整副本";
            }
        }
        public static string Direction(string value) { return value == "sent" ? "发送" : value == "received" ? "接收" : "方向未知"; }
        public static string Kind(string value) { return value == "file" ? "文件" : value == "photo" ? "照片" : "类别未知"; }
        public static string Name(string name, string id) { return !String.IsNullOrEmpty(name) ? name : !String.IsNullOrEmpty(id) ? id + "（名称未知）" : "未知"; }
        public static string Time(long? value)
        {
            if (!value.HasValue) return "时间未知";
            try { return DateTimeOffset.FromUnixTimeSeconds(value.Value).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"); }
            catch (ArgumentOutOfRangeException) { return "时间未知"; }
        }
        public static string Error(string code)
        {
            switch (code)
            {
                case "INVALID_BACKUP_ROOT": case "UNSAFE_PATH": return "备份目录无效。请选择微信数据目录以外的普通本机文件夹。";
                case "UNSAFE_LINK": case "BACKUP_INSIDE_WECHAT": case "BACKUP_ROOT_NOT_ABSOLUTE": case "BACKUP_ROOT_TOO_LONG":
                case "BACKUP_PATH_TOO_LONG": case "BACKUP_ROOT_UNSUPPORTED": return "备份目录无效。请选择微信数据目录以外、路径较短且不含目录链接的本机文件夹。";
                case "DISK_FULL": return "备份磁盘空间不足。已完成的文件保留，可释放空间后重试。";
                case "PERMISSION_DENIED": case "ACCESS_DENIED": return "文件或备份目录无法访问，请检查访问权限。";
                case "MANIFEST_VERSION": case "UNSUPPORTED_MANIFEST_VERSION": return "此清单版本不兼容，原有备份保持不变。";
                case "MANIFEST_NOT_FOUND": return "这个账号尚无备份清单，可以先执行一次历史检查。";
                case "MANIFEST_UNAVAILABLE": return "这个账号的备份清单暂不可读，原清单已保留。其他账号仍可查看和备份。";
                case "CANCELLED": return "备份操作已取消，已经保存的文件和记录仍保留。";
                case "BACKUP_FAILED": return "本次备份操作未完成。已保存的文件和清单保留，可重试。";
                default: return HistoryWorker.ErrorText(code);
            }
        }

        public static string AttachmentReason(string code)
        {
            switch (code)
            {
                case "WAITING_LOCAL_DOWNLOAD": case "ATTACHMENT_COMPLETION_UNKNOWN": case "IMAGE_CACHE_INCOMPLETE":
                case "SOURCE_CHANGED": case "SOURCE_LENGTH_MISMATCH": case "LENGTH_MISMATCH":
                    return "本机内容尚未下载完整或仍在变化，后续检查会重试。";
                case "LOCAL_ATTACHMENT_MISSING": case "LOCAL_COPY_UNAVAILABLE":
                    return "未找到可用本机副本；这不表示已经过期，可以在微信下载后重试。";
                case "RESOURCE_ASSOCIATION_AMBIGUOUS": case "RESOURCE_ASSOCIATION_MISSING":
                case "SENDER_UNKNOWN": case "UNVERIFIED_IDENTITY": case "MESSAGE_IDENTITY_CONFLICT":
                    return "当前来源无法唯一确认这条记录与附件的对应关系，未保存不确定的内容。";
                case "IMAGE_CONVERTER_UNAVAILABLE":
                    return "图片解码组件缺失，请保留便携包中完整的 reader 和 ffmpeg 文件夹。";
                case "IMAGE_FORMAT_UNSUPPORTED": case "WXGF_LAYOUT_UNSUPPORTED": case "WXGF_MULTIFRAME_UNSUPPORTED":
                case "WXGF_SIZE_UNSUPPORTED": case "IMAGE_DIMENSIONS_UNSUPPORTED": case "RESOURCE_LAYOUT_UNSUPPORTED":
                    return "这份图片的格式、尺寸或资源结构暂不支持，未将其当作成功副本。";
                case "IMAGE_MATERIAL_UNAVAILABLE":
                    return "当前账号的照片缓存暂时无法解码，保留记录并等待后续检查。";
                case "IMAGE_CONVERSION_TIMEOUT":
                    return "本次图片处理超时，可以稍后重试。";
                case "OUTPUT_INVALID": case "IMAGE_CONVERSION_FAILED": case "IMAGE_DIMENSIONS_MISMATCH":
                case "MD5_MISMATCH": case "HASH_MISMATCH":
                    return "内容未通过完整性或图片解码检查，未保存为成功副本。";
                case "TARGET_CONFLICT": case "TARGET_EXISTS": case "TARGET_CHANGED": case "TARGET_MODIFIED":
                    return "备份文件已被改动或存在不同内容；已保留原文件，可显式重试另存副本。";
                case "DEDUP_TARGET_CHANGED":
                    return "可复用的备份文件发生变化，本次未复用，后续检查会重试。";
                case "CLEANUP_PENDING":
                    return "临时文件暂时无法清理，已保留恢复记录，后续检查会继续处理。";
                case "DISK_FULL": case "ACCESS_DENIED": case "PERMISSION_DENIED": case "CANCELLED":
                    return Error(code);
                default: return String.IsNullOrEmpty(code) ? "" : "本次处理未完成，已有记录保留，可稍后重试。";
            }
        }
    }
}

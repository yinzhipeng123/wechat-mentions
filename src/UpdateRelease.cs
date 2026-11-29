using System;

namespace WechatMentions
{
    internal sealed class UpdateException : Exception
    {
        public string Code { get; private set; }
        public UpdateException(string code) : this(code, "更新操作未完成（" + code + "）。") { }
        public UpdateException(string code, string message) : base(message) { Code = code; }
        public UpdateException(string code, string message, Exception inner) : base(message, inner) { Code = code; }
    }

    internal sealed class UpdateAsset
    {
        public string Name;
        public string Url;
        public long Size;
        public string Digest;
    }

    internal sealed class UpdateRelease
    {
        public Version Version;
        public string Tag;
        public string Notes;
        public string PageUrl;
        public UpdateAsset Package;
        public UpdateAsset Checksum;
    }

    internal sealed class UpdateProgress
    {
        public string Phase;
        public long Completed;
        public long Total;
    }

    internal sealed class PreparedUpdate
    {
        public string DirectoryPath;
        public string SessionDirectory;
        public Version Version;
        public string PackageSha256;
    }
}

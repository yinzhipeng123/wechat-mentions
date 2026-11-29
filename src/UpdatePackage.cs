using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace WechatMentions
{
    internal static class UpdatePackage
    {
        internal const int MaximumEntries = 15000;
        internal const long MaximumFileBytes = 256L * 1024 * 1024;
        internal const long MaximumExpandedBytes = 1024L * 1024 * 1024;
        private const int MaximumManifestBytes = 4 * 1024 * 1024;
        private static readonly Regex HashPattern = new Regex("\\A[0-9a-fA-F]{64}\\z", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> Executables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "WechatMentions.exe", "WechatMentions.Updater.exe", "reader/WechatMentions.Reader.exe", "reader/ffmpeg/ffmpeg.exe"
        };

        internal static string SafeRelativePath(string path)
        {
            if (String.IsNullOrEmpty(path) || path.Length > 180 || path[0] == '/' || path[0] == '\\')
                throw InvalidPath();
            string canonical = path.Replace('\\', '/');
            string[] pieces = canonical.Split('/');
            if (pieces.Length > 20) throw InvalidPath();
            foreach (string piece in pieces)
            {
                if (piece.Length == 0 || piece.Length > 128 || piece == "." || piece == ".." ||
                    piece.EndsWith(".", StringComparison.Ordinal) || piece.EndsWith(" ", StringComparison.Ordinal))
                    throw InvalidPath();
                foreach (char character in piece)
                    if (character < 32 || character == 127 || "<>:\"|?*".IndexOf(character) >= 0) throw InvalidPath();
                string stem = piece.Split('.')[0].ToUpperInvariant();
                if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" ||
                    stem == "CONIN$" || stem == "CONOUT$" || stem == "CLOCK$" ||
                    Regex.IsMatch(stem, "^(COM|LPT)[1-9¹²³]$", RegexOptions.CultureInvariant)) throw InvalidPath();
            }
            return canonical;
        }

        private static UpdateException InvalidPath()
        { return new UpdateException("unsafe_path", "更新包中存在不安全的文件路径，已停止更新。"); }

        internal static bool IsWithin(string path, string root)
        {
            string fullPath = Path.GetFullPath(path);
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        internal static void RequireNoReparseAncestors(string path)
        {
            string current = Path.GetFullPath(path);
            while (!String.IsNullOrEmpty(current))
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new UpdateException("unsafe_link", "更新路径包含链接或目录联接，已停止更新。");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                string parent = Path.GetDirectoryName(current);
                if (String.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
                current = parent;
            }
        }

        internal static string Sha256(string path)
        { return Sha256(path, CancellationToken.None); }

        internal static string Sha256(string path, CancellationToken token)
        {
            RequireNoReparseAncestors(path);
            using (FileStream input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SHA256 hash = SHA256.Create())
            {
                byte[] buffer = new byte[81920];
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    hash.TransformBlock(buffer, 0, count, buffer, 0);
                }
                token.ThrowIfCancellationRequested();
                hash.TransformFinalBlock(new byte[0], 0, 0);
                return Hex(hash.Hash);
            }
        }

        internal static string Hex(byte[] value)
        {
            StringBuilder text = new StringBuilder(value.Length * 2);
            foreach (byte part in value) text.Append(part.ToString("x2", CultureInfo.InvariantCulture));
            return text.ToString();
        }

        internal static bool IsHash(string text)
        { return text != null && HashPattern.IsMatch(text); }

        internal static Dictionary<string, string> ReadManifest(string directory)
        {
            RequireNoReparseAncestors(directory);
            string manifestPath = Path.Combine(directory, "SHA256.txt");
            RequireNoReparseAncestors(manifestPath);
            FileInfo info = new FileInfo(manifestPath);
            if (!info.Exists || info.Length == 0 || info.Length > MaximumManifestBytes)
                throw new UpdateException("manifest_missing", "更新包缺少有效的逐文件校验清单。");
            Dictionary<string, string> files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (StreamReader reader = new StreamReader(manifestPath, new UTF8Encoding(false, true), true))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    if (line.Length < 67 || line.Length > 250 || !IsHash(line.Substring(0, 64)) || line[64] != ' ' || line[65] != ' ')
                        throw new UpdateException("manifest_invalid", "更新包的逐文件校验清单格式不正确。");
                    string name = SafeRelativePath(line.Substring(66));
                    if (String.Equals(name, "SHA256.txt", StringComparison.OrdinalIgnoreCase) || files.ContainsKey(name) || files.Count >= MaximumEntries)
                        throw new UpdateException("manifest_invalid", "更新包的逐文件校验清单包含重复或无效项目。");
                    files.Add(name, line.Substring(0, 64).ToLowerInvariant());
                }
            }
            if (files.Count == 0) throw new UpdateException("manifest_invalid", "更新包的逐文件校验清单为空。");
            return files;
        }

        internal static Dictionary<string, string> ValidateDirectory(string directory, Version expectedVersion)
        { return ValidateDirectory(directory, expectedVersion, CancellationToken.None); }

        internal static Dictionary<string, string> ValidateDirectory(string directory, Version expectedVersion, CancellationToken token)
        {
            if (expectedVersion != null)
                expectedVersion = new Version(expectedVersion.Major, expectedVersion.Minor, Math.Max(0, expectedVersion.Build), Math.Max(0, expectedVersion.Revision));
            if (expectedVersion == null || expectedVersion < new Version(0, 6, 0, 0))
                throw new UpdateException("unsupported_version", "此版本不支持应用内安装，请使用完整便携包手动升级。");
            string root = Path.GetFullPath(directory);
            RequireNoReparseAncestors(root);
            Dictionary<string, string> manifest = ReadManifest(root);
            HashSet<string> actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            Walk(root, root, actual, ref total, token);
            if (actual.Count != manifest.Count + 1 || !actual.Contains("SHA256.txt"))
                throw new UpdateException("manifest_coverage", "更新包的文件与校验清单不一致。");
            foreach (KeyValuePair<string, string> item in manifest)
            {
                token.ThrowIfCancellationRequested();
                if (!actual.Contains(item.Key)) throw new UpdateException("manifest_coverage", "更新包的文件与校验清单不一致。");
                string path = Path.Combine(root, item.Key.Replace('/', Path.DirectorySeparatorChar));
                if (!String.Equals(Sha256(path, token), item.Value, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("file_checksum", "更新包中的文件校验失败，请重新下载。");
            }
            string[] required = { "WechatMentions.exe", "WechatMentions.exe.config", "WechatMentions.Updater.exe",
                "WechatMentions.Updater.exe.config", "reader/WechatMentions.Reader.exe", "reader/_internal/base_library.zip", "reader/ffmpeg/ffmpeg.exe" };
            foreach (string name in required)
                if (!manifest.ContainsKey(name)) throw new UpdateException("required_file", "更新包缺少必要的程序或运行组件。");
            CheckVersion(Path.Combine(root, "WechatMentions.exe"), expectedVersion);
            CheckVersion(Path.Combine(root, "WechatMentions.Updater.exe"), expectedVersion);
            manifest.Add("SHA256.txt", Sha256(Path.Combine(root, "SHA256.txt"), token));
            return manifest;
        }

        private static void CheckVersion(string path, Version expected)
        {
            try
            {
                Version assembly = AssemblyName.GetAssemblyName(path).Version;
                FileVersionInfo file = FileVersionInfo.GetVersionInfo(path);
                Version version = new Version(file.FileMajorPart, file.FileMinorPart, file.FileBuildPart, file.FilePrivatePart);
                if (assembly != expected || version != expected)
                    throw new UpdateException("program_version", "更新包中的程序版本与发行版本不一致。");
            }
            catch (BadImageFormatException)
            { throw new UpdateException("program_version", "更新包中的程序格式不正确。"); }
        }

        private static void Walk(string root, string directory, HashSet<string> files, ref long total, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            RequireNoReparseAncestors(directory);
            foreach (string path in Directory.GetFiles(directory))
            {
                token.ThrowIfCancellationRequested();
                RequireNoReparseAncestors(path);
                string name = SafeRelativePath(path.Substring(root.TrimEnd(Path.DirectorySeparatorChar).Length + 1));
                ValidateContentPath(name, false);
                FileInfo info = new FileInfo(path);
                if (info.Length > MaximumFileBytes || total > MaximumExpandedBytes - info.Length || !files.Add(name) || files.Count > MaximumEntries)
                    throw new UpdateException("package_limit", "更新包的大小或文件数量超出安全限制。");
                total += info.Length;
            }
            foreach (string child in Directory.GetDirectories(directory))
            {
                string name = SafeRelativePath(child.Substring(root.TrimEnd(Path.DirectorySeparatorChar).Length + 1));
                ValidateContentPath(name, true);
                Walk(root, child, files, ref total, token);
            }
        }

        private static void ValidateContentPath(string name, bool directory)
        {
            string first = name.Split('/')[0];
            bool tree = first.Equals("reader", StringComparison.OrdinalIgnoreCase) || first.Equals("docs", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("licenses", StringComparison.OrdinalIgnoreCase);
            if (!tree && (directory || name.IndexOf('/') >= 0 || !(Executables.Contains(name) ||
                name.Equals("WechatMentions.exe.config", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("WechatMentions.Updater.exe.config", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("使用说明.md", StringComparison.OrdinalIgnoreCase) || name.Equals("SHA256.txt", StringComparison.OrdinalIgnoreCase))))
                throw new UpdateException("unexpected_file", "更新包中存在未允许的文件或目录。");
            if (directory) return;
            string extension = Path.GetExtension(name).ToLowerInvariant();
            if (extension == ".exe" && !Executables.Contains(name))
                throw new UpdateException("unexpected_executable", "更新包中存在未允许的可执行程序。");
            if ((extension == ".dll" || extension == ".pyd") && !name.StartsWith("reader/", StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("unexpected_executable", "更新包中存在未允许的程序组件。");
            if (extension == ".zip" && !name.Equals("reader/_internal/base_library.zip", StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("unexpected_file", "更新包中存在未允许的压缩文件。");
            string forbidden = "|.com|.scr|.msi|.msp|.msix|.appx|.bat|.cmd|.ps1|.psm1|.psd1|.vbs|.vbe|.js|.jse|.wsf|.wsh|.hta|.lnk|.url|.reg|.db|.sqlite|.sqlite3|.log|";
            if (extension.Length > 0 && forbidden.IndexOf("|" + extension + "|", StringComparison.Ordinal) >= 0)
                throw new UpdateException("unexpected_file", "更新包中存在未允许的文件类型。");
        }

        internal static void Extract(string archivePath, string destination, IProgress<UpdateProgress> progress, CancellationToken token)
        {
            RequireNoReparseAncestors(archivePath);
            RequireNoReparseAncestors(destination);
            if (Directory.Exists(destination) && Directory.GetFileSystemEntries(destination).Length != 0)
                throw new UpdateException("stage_not_empty", "更新解压目录不为空，请重新下载。");
            Directory.CreateDirectory(destination);
            string root = Path.GetFullPath(destination);
            using (FileStream input = File.OpenRead(archivePath))
            using (ZipArchive archive = new ZipArchive(input, ZipArchiveMode.Read, false))
            {
                if (archive.Entries.Count == 0 || archive.Entries.Count > MaximumEntries)
                    throw new UpdateException("package_limit", "更新包的文件数量超出安全限制。");
                Dictionary<string, bool> paths = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                List<KeyValuePair<ZipArchiveEntry, string>> entries = new List<KeyValuePair<ZipArchiveEntry, string>>();
                long total = 0;
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string raw = entry.FullName.Replace('\\', '/');
                    bool isDirectory = raw.EndsWith("/", StringComparison.Ordinal);
                    string name = SafeRelativePath(isDirectory ? raw.Substring(0, raw.Length - 1) : raw);
                    ValidateContentPath(name, isDirectory);
                    int unixType = (entry.ExternalAttributes >> 16) & 0xF000;
                    int dosAttributes = entry.ExternalAttributes & 0xFFFF;
                    if ((dosAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                        (unixType != 0 && unixType != 0x8000 && unixType != 0x4000) ||
                        (unixType == 0x4000 && !isDirectory) || (unixType == 0x8000 && isDirectory) ||
                        ((dosAttributes & (int)FileAttributes.Directory) != 0 && !isDirectory))
                        throw new UpdateException("unsafe_link", "更新压缩包中存在链接或特殊文件。");
                    if (paths.ContainsKey(name)) throw new UpdateException("duplicate_path", "更新压缩包包含重复文件路径。");
                    paths.Add(name, isDirectory);
                    if ((isDirectory && entry.Length != 0) || entry.Length > MaximumFileBytes || total > MaximumExpandedBytes - entry.Length ||
                        (entry.Length > 1024 * 1024 && (entry.CompressedLength == 0 || entry.Length / Math.Max(1, entry.CompressedLength) > 1000)))
                        throw new UpdateException("package_limit", "更新压缩包解压大小超出安全限制。");
                    total += entry.Length;
                    entries.Add(new KeyValuePair<ZipArchiveEntry, string>(entry, name));
                }
                foreach (KeyValuePair<string, bool> item in paths)
                {
                    string parent = item.Key;
                    while (parent.LastIndexOf('/') >= 0)
                    {
                        parent = parent.Substring(0, parent.LastIndexOf('/'));
                        bool directory;
                        if (paths.TryGetValue(parent, out directory) && !directory)
                            throw new UpdateException("path_collision", "更新压缩包中的文件和目录路径冲突。");
                    }
                }
                long completed = 0;
                foreach (KeyValuePair<ZipArchiveEntry, string> item in entries)
                {
                    token.ThrowIfCancellationRequested();
                    string path = Path.Combine(root, item.Value.Replace('/', Path.DirectorySeparatorChar));
                    if (!IsWithin(path, root)) throw InvalidPath();
                    RequireNoReparseAncestors(path);
                    if (paths[item.Value]) { Directory.CreateDirectory(path); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (Stream source = item.Key.Open())
                    using (FileStream output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        byte[] buffer = new byte[81920];
                        long written = 0;
                        int count;
                        while ((count = source.Read(buffer, 0, buffer.Length)) != 0)
                        {
                            token.ThrowIfCancellationRequested();
                            if (written > item.Key.Length - count) throw new UpdateException("package_limit", "更新文件解压后的大小与清单不符。");
                            output.Write(buffer, 0, count);
                            written += count;
                            completed += count;
                            if (progress != null) progress.Report(new UpdateProgress { Phase = "extracting", Completed = completed, Total = total });
                        }
                        if (written != item.Key.Length) throw new UpdateException("package_truncated", "更新压缩包内容不完整。");
                    }
                }
            }
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace UsbTraySharer
{
    /// <summary>
    /// 按程序目录 packages\SHA256SUMS.txt 校验随程序分发的文件。
    /// 按文件大小与修改时间做会话内缓存，避免重复启动隧道时反复全量哈希 30MB+ 文件。
    /// </summary>
    internal static class PackageVerifier
    {
        private static readonly Regex Line = new Regex(@"^([0-9a-fA-F]{64})\s+\*?(.+)$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private sealed class VerifiedStamp
        {
            public VerifiedStamp(long length, DateTime lastWriteUtc, string expectedHash)
            {
                Length = length;
                LastWriteUtc = lastWriteUtc;
                ExpectedHash = expectedHash;
            }

            public long Length { get; }
            public DateTime LastWriteUtc { get; }
            public string ExpectedHash { get; }
        }

        private static readonly ConcurrentDictionary<string, VerifiedStamp> VerifiedCache =
            new ConcurrentDictionary<string, VerifiedStamp>(StringComparer.OrdinalIgnoreCase);

        public static string PackageDirectory => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "packages");

        public static bool HasManifestEntry(string relativePath)
        {
            try
            {
                var normalized = relativePath.Replace('\\', '/');
                return LoadManifest().ContainsKey(normalized);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>校验 packages 下的相对路径文件（如 easytier/x64/easytier-core.exe），返回完整路径。</summary>
        public static string Verify(string relativePath)
        {
            var normalized = relativePath.Replace('\\', '/');
            var expected = LoadManifest().TryGetValue(normalized, out var hash)
                ? hash
                : throw new InvalidOperationException($"{normalized} 不在 SHA256SUMS.txt 中，拒绝运行。");

            var path = Path.Combine(PackageDirectory, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) throw new FileNotFoundException($"缺少文件：{path}");

            var info = new FileInfo(path);
            if (VerifiedCache.TryGetValue(normalized, out var cached) &&
                cached.Length == info.Length &&
                cached.LastWriteUtc == info.LastWriteTimeUtc &&
                cached.ExpectedHash == expected)
            {
                return path;
            }

            string actual;
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
                actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();

            if (actual != expected)
            {
                VerifiedCache.TryRemove(normalized, out _);
                throw new InvalidOperationException($"{normalized} 哈希不匹配（文件可能损坏或被替换），拒绝运行。");
            }

            VerifiedCache[normalized] = new VerifiedStamp(info.Length, info.LastWriteTimeUtc, expected);
            return path;
        }

        private static Dictionary<string, string> LoadManifest()
        {
            var manifest = Path.Combine(PackageDirectory, "SHA256SUMS.txt");
            if (!File.Exists(manifest)) throw new FileNotFoundException($"缺少校验清单：{manifest}");

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in File.ReadAllLines(manifest))
            {
                var match = Line.Match(line.Trim());
                if (match.Success) map[match.Groups[2].Value.Trim().Replace('\\', '/')] = match.Groups[1].Value.ToLowerInvariant();
            }
            return map;
        }
    }
}

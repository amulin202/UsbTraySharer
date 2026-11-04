using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace UsbTraySharer
{
    /// <summary>
    /// 按程序目录 packages\SHA256SUMS.txt 校验随程序分发的文件。
    /// EasyTier 的 exe 没有数字签名，启动前必须通过这里的哈希校验。
    /// </summary>
    internal static class PackageVerifier
    {
        private static readonly Regex Line = new Regex(@"^([0-9a-fA-F]{64})\s+\*?(.+)$", RegexOptions.CultureInvariant);

        public static string PackageDirectory => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "packages");

        /// <summary>校验 packages 下的相对路径文件（如 easytier/x64/easytier-core.exe），返回完整路径。</summary>
        public static string Verify(string relativePath)
        {
            var normalized = relativePath.Replace('\\', '/');
            var expected = LoadManifest().TryGetValue(normalized, out var hash)
                ? hash
                : throw new InvalidOperationException($"{normalized} 不在 SHA256SUMS.txt 中，拒绝运行。");

            var path = Path.Combine(PackageDirectory, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) throw new FileNotFoundException($"缺少文件：{path}");

            string actual;
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
                actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();

            if (actual != expected)
                throw new InvalidOperationException($"{normalized} 哈希不匹配（文件可能损坏或被替换），拒绝运行。");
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
                if (match.Success) map[match.Groups[2].Value.Trim()] = match.Groups[1].Value.ToLowerInvariant();
            }
            return map;
        }
    }
}

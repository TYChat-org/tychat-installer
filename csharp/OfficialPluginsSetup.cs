// TYChat 官方插件安装管理器
//
// 职责：
//   1. 找到 TYChat 主程序的安装目录（注册表 → 默认路径 → 正在运行的 tychat.exe → 手动选择）
//   2. 列出内置的官方插件（.xprplugin 单文件包，作为资源嵌在本 exe 里）
//   3. 用户勾选后，把包校验、解包导入到 <主程序>\ExPlugin\<id>\
//
// 支持 /S 静默（自动搜索 + 全部导入）、/DIR=<目录>、/uninstall（删除可卸载的官方插件目录）。
// 不依赖 TYChat 的任何 DLL；.xprplugin 的解析在本文件里独立实现。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TYChatOfficialPlugins
{
    internal sealed class PluginDef
    {
        public string Id;
        public string DisplayName;
        public string Description;
        public string Resource;
        public bool Uninstallable = true;
    }

    internal static class Catalog
    {
        public static readonly PluginDef[] Plugins = new PluginDef[]
        {
            new PluginDef
            {
                Id = "hub",
                DisplayName = "TYChat 服务端",
                Description = "内置 Hub，让本机成为聊天服务器",
                Resource = "TYCHAT_PLUGIN_HUB",
            },
            new PluginDef
            {
                Id = "ExPluginManager",
                DisplayName = "插件管理",
                Description = "官方内置插件管理器（随客户端自带，损坏时可重新导入）",
                Resource = "TYCHAT_PLUGIN_EXPLUGINMANAGER",
                Uninstallable = false,
            },
        };
    }

    // =======================================================================
    // .xprplugin 解析与安装（与 docs/xprplugin-format.md 对应，独立实现）
    // =======================================================================

    internal sealed class PackageEntry
    {
        public string Path;
        public byte[] Data;
    }

    internal sealed class PackageInfo
    {
        public string Id = "";
        public string Name = "";
        public string Version = "";
        public string Kind = "client"; // client = plugin.json；server = server-plugin.json
        public int FileCount;
        public long PayloadSize;
    }

    internal sealed class SigInfo
    {
        public bool Signed;
        public bool Valid;
        public int Alg;
        public string KeyId = "";
        public string Reason = "";
    }

    internal static class XprPackage
    {
        /// <summary>
        /// 验证 .xprplugin 的可选发布者签名（reserved 区 XSIG / Ed25519，规范见 protocol/docs/xprplugin-format.md §1.1）。
        /// 未签名：Signed=false；签名存在但无效：Signed=true, Valid=false。
        /// </summary>
        public static SigInfo VerifySignature(byte[] pkg)
        {
            SigInfo s = new SigInfo();
            if (pkg == null || pkg.Length < 384) return s;
            if (!(pkg[272] == (byte)'X' && pkg[273] == (byte)'S' && pkg[274] == (byte)'I' && pkg[275] == (byte)'G')) return s;
            s.Signed = true;
            s.Alg = pkg[276];
            byte[] pub = new byte[32];
            Array.Copy(pkg, 280, pub, 0, 32);
            byte[] sig = new byte[64];
            Array.Copy(pkg, 312, sig, 0, 64);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(pub);
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2"));
                s.KeyId = sb.ToString();
            }
            if (s.Alg != 1) { s.Reason = "不支持的签名算法：" + s.Alg; return s; }
            byte[] msg = new byte[pkg.Length];
            Array.Copy(pkg, msg, pkg.Length);
            for (int i = 272; i < 384; i++) msg[i] = 0; // 签名输入：reserved 112 字节清零
            s.Valid = XprEd25519.Ed25519.Verify(pub, msg, sig);
            if (!s.Valid) s.Reason = "签名验证失败（包内容被改动，或不是该发布者签发的）";
            return s;
        }

        private const int HeaderSize = 384;
        private const int OffFormatVersion = 8;
        private const int OffHeaderSize = 12;
        private const int OffFlags = 16;
        private const int OffArchiveSize = 20;
        private const int OffPayloadOffset = 24;
        private const int OffPayloadSize = 28;
        private const int OffPayloadSha = 36;
        private const int OffPluginId = 72;
        private const int OffPluginName = 136;
        private const int OffPluginVersion = 200;
        private const int OffManifestSha = 232;
        private const int OffFileCount = 264;
        private const int OffHeaderCrc = 268;

        // 输入上限（与 docs/xprplugin-format.md 一致；先检查上限再分配/解压）
        private const long MaxPayloadBytes = 256L * 1024 * 1024;
        private const long MaxArchiveBytes = 256L * 1024 * 1024;
        private const int MaxFileCount = 20000;
        private const long MaxSingleFileBytes = 128L * 1024 * 1024;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private static uint U32(byte[] b, int off)
        {
            return (uint)(b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24));
        }

        private static byte[] Sha256(byte[] data)
        {
            using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(data);
        }

        private static bool SameBytes(byte[] a, int aOff, byte[] b, int bOff, int len)
        {
            for (int i = 0; i < len; i++) if (a[aOff + i] != b[bOff + i]) return false;
            return true;
        }

        private static string FixedString(byte[] b, int off, int len)
        {
            int end = off;
            while (end < off + len && b[end] != 0) end++;
            return Encoding.UTF8.GetString(b, off, end - off);
        }

        private static uint Crc32(byte[] b, int len)
        {
            uint[] table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (0xedb88320u ^ (c >> 1)) : (c >> 1);
                table[i] = c;
            }
            uint crc = 0xffffffffu;
            for (int i = 0; i < len; i++) crc = table[(crc ^ b[i]) & 0xff] ^ (crc >> 8);
            return crc ^ 0xffffffffu;
        }

        private static readonly HashSet<string> ReservedDevices =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CON", "PRN", "AUX", "NUL",
                "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
            };

        private static bool IsValidPathSegment(string seg)
        {
            if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..") return false;
            if (seg.EndsWith(".") || seg.EndsWith(" ")) return false;
            foreach (char c in seg)
            {
                if (c < 0x20) return false;
                if (c == '<' || c == '>' || c == '"' || c == '|' || c == '?' || c == '*') return false;
            }
            int dot = seg.IndexOf('.');
            string baseName = (dot >= 0 ? seg.Substring(0, dot) : seg).TrimEnd(' ', '.');
            if (ReservedDevices.Contains(baseName)) return false;
            return true;
        }

        private static bool IsSafePath(string p)
        {
            if (string.IsNullOrEmpty(p) || Encoding.UTF8.GetByteCount(p) > 1024) return false;
            if (p.StartsWith("/") || p.Contains("\\") || p.Contains(":")) return false;
            foreach (string seg in p.Split('/'))
            {
                if (!IsValidPathSegment(seg)) return false;
            }
            return true;
        }

        // ---- payload 解密（AES-256-CBC，密钥内置：混淆级保护，非强安全）----

        private const string KeyPhrase = "TYChat/XPRPLUG/v1/7f3a9c2e5b1d4f80";

        private static byte[] DecryptPayload(byte[] payload)
        {
            if (payload.Length < 32) throw new Exception("加密 payload 太短");
            byte[] iv = new byte[16];
            Array.Copy(payload, 0, iv, 0, 16);
            byte[] body = new byte[payload.Length - 16];
            Array.Copy(payload, 16, body, 0, body.Length);

            try
            {
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] key = sha.ComputeHash(Encoding.UTF8.GetBytes(KeyPhrase));
                    using (Aes aes = Aes.Create())
                    {
                        aes.KeySize = 256;
                        aes.Mode = CipherMode.CBC;
                        aes.Padding = PaddingMode.PKCS7;
                        aes.Key = key;
                        aes.IV = iv;
                        using (ICryptoTransform dec = aes.CreateDecryptor())
                        using (MemoryStream outMs = new MemoryStream())
                        {
                            using (MemoryStream inMs = new MemoryStream(body))
                            using (CryptoStream cs = new CryptoStream(inMs, dec, CryptoStreamMode.Read))
                            {
                                cs.CopyTo(outMs);
                            }
                            return outMs.ToArray();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                throw new Exception("解密失败（插件包已损坏、被篡改或密钥不匹配）：" + ex.Message);
            }
        }

        // ---- 完整校验 ----

        private static void Validate(byte[] pkg, out PackageInfo info, out List<PackageEntry> entries)
        {
            info = new PackageInfo();
            entries = new List<PackageEntry>();

            if (pkg == null || pkg.Length < HeaderSize) throw new Exception("插件包太小，不是有效的 .xprplugin 文件");

            if (Encoding.ASCII.GetString(pkg, 0, 7) != "XPRPLUG" || pkg[7] != 0)
                throw new Exception("不是 .xprplugin 文件（magic 不匹配）");

            uint formatVersion = U32(pkg, OffFormatVersion);
            if (formatVersion != 1) throw new Exception("不支持的格式版本：" + formatVersion);
            if (U32(pkg, OffHeaderSize) != HeaderSize) throw new Exception("headerSize 不是 384");
            if (U32(pkg, OffPayloadOffset) != HeaderSize) throw new Exception("payloadOffset 不是 384");

            uint wantedCrc = U32(pkg, OffHeaderCrc);
            if (wantedCrc != Crc32(pkg, OffHeaderCrc))
                throw new Exception("头部 CRC-32 不匹配（文件已损坏或被改动）");

            uint archiveSize = U32(pkg, OffArchiveSize);
            ulong payloadSize64 = U32(pkg, OffPayloadSize) | ((ulong)U32(pkg, OffPayloadSize + 4) << 32);
            if (payloadSize64 > (ulong)MaxPayloadBytes)
                throw new Exception("payloadSize 超过上限（256 MiB）：" + payloadSize64);
            if (payloadSize64 > (ulong)(pkg.Length - HeaderSize)) throw new Exception("payload 越界");
            if (archiveSize > MaxArchiveBytes)
                throw new Exception("archiveSize 超过上限（256 MiB）：" + archiveSize);
            uint fileCountU = U32(pkg, OffFileCount);
            if (fileCountU > MaxFileCount)
                throw new Exception("fileCount 超过上限（" + MaxFileCount + "）：" + fileCountU);
            int payloadSize = (int)payloadSize64;

            byte[] payloadSha = new byte[32];
            Array.Copy(pkg, OffPayloadSha, payloadSha, 0, 32);
            byte[] payload = new byte[payloadSize];
            Array.Copy(pkg, HeaderSize, payload, 0, payloadSize);
            if (!SameBytes(Sha256(payload), 0, payloadSha, 0, 32))
                throw new Exception("payload SHA-256 不匹配（文件已损坏或被篡改）");

            // 加密包（flags bit1）：payload = IV(16) + AES-256-CBC 密文，解出 zlib 流；
            // 未加密的旧包（bit1=0）直接当 zlib 流处理。
            bool encrypted = (U32(pkg, OffFlags) & 2) != 0;
            byte[] zdata = encrypted ? DecryptPayload(payload) : payload;

            // zlib：2 字节头 + raw deflate + 4 字节 adler32
            byte[] archive;
            try
            {
                using (MemoryStream ms = new MemoryStream(zdata, 2, zdata.Length - 6))
                using (DeflateStream ds = new DeflateStream(ms, CompressionMode.Decompress))
                using (MemoryStream outMs = new MemoryStream((int)archiveSize))
                {
                    byte[] buf = new byte[65536];
                    int n;
                    while ((n = ds.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (outMs.Length + n > archiveSize)
                            throw new Exception("解压输出超过声明的 archiveSize");
                        outMs.Write(buf, 0, n);
                    }
                    archive = outMs.ToArray();
                }
            }
            catch (Exception ex)
            {
                throw new Exception("解压失败：" + ex.Message);
            }
            if (archive.Length != (int)archiveSize)
                throw new Exception("解压后大小不符（期望 " + archiveSize + "，得到 " + archive.Length + "）");

            if (archive.Length < 12 ||
                archive[0] != (byte)'X' || archive[1] != (byte)'A' || archive[2] != (byte)'R' ||
                archive[3] != (byte)'C' || archive[4] != (byte)'H' || archive[5] != (byte)'1' ||
                archive[6] != 0 || archive[7] != 0)
                throw new Exception("归档头非法");

            uint countU = U32(archive, 8);
            int fileCount = (int)fileCountU;
            if (countU != fileCountU)
                throw new Exception("文件数与头部不一致（头 " + fileCount + "，归档 " + countU + "）");
            int count = (int)countU;

            int pos = 12;
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                if (pos + 2 > archive.Length) throw new Exception("归档被截断（条目 " + i + "）");
                int pathLen = archive[pos] | (archive[pos + 1] << 8);
                pos += 2;
                if (pathLen <= 0 || pathLen > 1024 || pos + pathLen + 4 > archive.Length)
                    throw new Exception("归档条目 " + i + " 路径非法或越界");

                string rel;
                try { rel = StrictUtf8.GetString(archive, pos, pathLen); }
                catch { throw new Exception("归档条目 " + i + " 路径不是合法 UTF-8"); }
                pos += pathLen;

                uint sizeU = U32(archive, pos);
                pos += 4;
                if (sizeU > MaxSingleFileBytes)
                    throw new Exception("归档条目 " + i + " 超过单文件上限（128 MiB）：" + sizeU);
                int size = (int)sizeU;
                if (pos + size > archive.Length) throw new Exception("归档条目 " + i + " 数据越界");

                byte[] data = new byte[size];
                Array.Copy(archive, pos, data, 0, size);
                pos += size;

                if (!IsSafePath(rel)) throw new Exception("归档包含不安全路径：" + rel);
                if (!seen.Add(rel)) throw new Exception("归档包含重复或大小写冲突的路径：" + rel);

                PackageEntry e = new PackageEntry();
                e.Path = rel;
                e.Data = data;
                entries.Add(e);
            }
            if (pos != archive.Length) throw new Exception("归档尾部有多余数据");

            // 路径冲突：a 是文件，同时又有 a/b
            foreach (PackageEntry e in entries)
            {
                string[] segs = e.Path.Split('/');
                StringBuilder prefix = new StringBuilder();
                for (int i = 1; i < segs.Length; i++)
                {
                    if (i > 1) prefix.Append('/');
                    prefix.Append(segs[i - 1]);
                    if (seen.Contains(prefix.ToString())) throw new Exception("路径冲突：" + e.Path);
                }
            }

            uint flags = U32(pkg, OffFlags);
            bool isServer = (flags & 1) != 0;
            string manifestName = isServer ? "server-plugin.json" : "plugin.json";

            byte[] manifest = null;
            foreach (PackageEntry e in entries)
            {
                if (e.Path == manifestName) { manifest = e.Data; break; }
            }
            if (manifest == null) throw new Exception("包内缺少 " + manifestName);

            byte[] manifestSha = new byte[32];
            Array.Copy(pkg, OffManifestSha, manifestSha, 0, 32);
            if (!SameBytes(Sha256(manifest), 0, manifestSha, 0, 32))
                throw new Exception(manifestName + " 的 SHA-256 与头部不一致");

            string id = FixedString(pkg, OffPluginId, 64);
            string innerId = ExtractJsonString(Encoding.UTF8.GetString(manifest), "id");
            if (innerId != id)
                throw new Exception(manifestName + " 的 id（" + innerId + "）与头部（" + id + "）不一致");

            info.Kind = isServer ? "server" : "client";
            info.Id = id;
            info.Name = FixedString(pkg, OffPluginName, 64);
            info.Version = FixedString(pkg, OffPluginVersion, 32);
            info.FileCount = fileCount;
            info.PayloadSize = (long)payloadSize64;
        }

        internal static string ExtractJsonString(string json, string key)
        {
            // 只用于读 manifest 里的 "id"，够用即可
            string needle = "\"" + key + "\"";
            int i = json.IndexOf(needle, StringComparison.Ordinal);
            if (i < 0) return "";
            i = json.IndexOf(':', i + needle.Length);
            if (i < 0) return "";
            i = json.IndexOf('"', i + 1);
            if (i < 0) return "";
            int j = json.IndexOf('"', i + 1);
            if (j < 0) return "";
            return json.Substring(i + 1, j - i - 1);
        }

        public static PackageInfo ReadInfo(byte[] pkg)
        {
            PackageInfo info;
            List<PackageEntry> entries;
            Validate(pkg, out info, out entries);
            return info;
        }

        /// <summary>完整校验并安装到 pluginBaseDir/&lt;id&gt;；覆盖前备份旧目录到 .backups（保留）。</summary>
        public static PackageInfo Install(byte[] pkg, string pluginBaseDir, bool overwrite)
        {
            PackageInfo info;
            List<PackageEntry> entries;
            Validate(pkg, out info, out entries);

            Directory.CreateDirectory(pluginBaseDir);
            string staging = Path.Combine(pluginBaseDir, ".staging-" + Guid.NewGuid().ToString("N"));

            try
            {
                foreach (PackageEntry e in entries)
                {
                    string target = Path.Combine(staging, e.Path.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.WriteAllBytes(target, e.Data);
                }

                string finalDir = Path.Combine(pluginBaseDir, info.Id);
                string old = null;
                if (Directory.Exists(finalDir))
                {
                    if (!overwrite)
                    {
                        throw new Exception("插件 " + info.Id + " 已存在");
                    }
                    BackupDir(finalDir, pluginBaseDir, info.Id);
                    old = finalDir + ".old-" + Guid.NewGuid().ToString("N");
                    Directory.Move(finalDir, old);
                }

                try
                {
                    Directory.Move(staging, finalDir);
                }
                catch
                {
                    if (old != null && !Directory.Exists(finalDir)) Directory.Move(old, finalDir);
                    throw;
                }

                if (old != null) TryDeleteDir(old);
                return info;
            }
            finally
            {
                TryDeleteDir(staging);
            }
        }

        /** 备份目录到 <pluginBaseDir>/.backups/<id>-<时间戳>（同秒冲突接毫秒/数字，不插额外连字符）。 */
        internal static string BackupDir(string sourceDir, string pluginBaseDir, string id)
        {
            string root = Path.Combine(pluginBaseDir, ".backups");
            Directory.CreateDirectory(root);
            DateTime now = DateTime.Now;
            string name = id + "-" + now.ToString("yyyyMMdd-HHmmss");
            string dest = Path.Combine(root, name);
            if (Directory.Exists(dest) || File.Exists(dest))
            {
                name = id + "-" + now.ToString("yyyyMMdd-HHmmssfff");
                dest = Path.Combine(root, name);
                int n = 2;
                while (Directory.Exists(dest) || File.Exists(dest))
                {
                    dest = Path.Combine(root, name + n.ToString());
                    n++;
                }
            }
            CopyDirRecursive(sourceDir, dest);
            return dest;
        }

        private static void CopyDirRecursive(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.GetFiles(from))
            {
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
            }
            foreach (string dir in Directory.GetDirectories(from))
            {
                CopyDirRecursive(dir, Path.Combine(to, Path.GetFileName(dir)));
            }
        }

        public static void Uninstall(string id, string pluginBaseDir)
        {
            string dir = Path.Combine(pluginBaseDir, id);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        // ---- 旧式 zip 载荷 → .xprplugin 转换 + 包构建（插件安装器识别用） ----

        internal static bool HasXprMagic(byte[] d)
        {
            return d != null && d.Length >= 8 &&
                   d[0] == 'X' && d[1] == 'P' && d[2] == 'R' && d[3] == 'P' &&
                   d[4] == 'L' && d[5] == 'U' && d[6] == 'G' && d[7] == 0;
        }

        internal static bool HasZipMagic(byte[] d)
        {
            return d != null && d.Length >= 4 && d[0] == 'P' && d[1] == 'K' && d[2] == 3 && d[3] == 4;
        }

        private static void PutU32(byte[] b, int off, uint v)
        {
            b[off] = (byte)v;
            b[off + 1] = (byte)(v >> 8);
            b[off + 2] = (byte)(v >> 16);
            b[off + 3] = (byte)(v >> 24);
        }

        private static void WriteFixed(byte[] h, int off, int size, string s)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s ?? "");
            int n = Math.Min(bytes.Length, size);
            Array.Copy(bytes, 0, h, off, n);
        }

        private static bool IsValidId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
            foreach (char c in id)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') || c == '-' || c == '_';
                if (!ok) return false;
            }
            return true;
        }

        private static uint Adler32(byte[] data)
        {
            uint a = 1, b = 0;
            int i = 0;
            while (i < data.Length)
            {
                int n = Math.Min(data.Length - i, 5552);
                for (int k = 0; k < n; k++)
                {
                    a += data[i + k];
                    b += a;
                }
                a %= 65521;
                b %= 65521;
                i += n;
            }
            return (b << 16) | a;
        }

        private static byte[] ZlibCompress(byte[] data)
        {
            byte[] raw;
            using (MemoryStream ms = new MemoryStream())
            {
                using (DeflateStream ds = new DeflateStream(ms, CompressionMode.Compress, true))
                {
                    ds.Write(data, 0, data.Length);
                }
                raw = ms.ToArray();
            }
            uint ad = Adler32(data);
            byte[] outBytes = new byte[2 + raw.Length + 4];
            outBytes[0] = 0x78;
            outBytes[1] = 0x9C;
            Array.Copy(raw, 0, outBytes, 2, raw.Length);
            int o = 2 + raw.Length;
            outBytes[o] = (byte)(ad >> 24);
            outBytes[o + 1] = (byte)(ad >> 16);
            outBytes[o + 2] = (byte)(ad >> 8);
            outBytes[o + 3] = (byte)ad;
            return outBytes;
        }

        /** AES-256-CBC(PKCS7) 加密：返回 IV(16) + 密文（与 DecryptPayload 互逆） */
        private static byte[] EncryptPayload(byte[] plain)
        {
            byte[] key;
            using (SHA256 sha = SHA256.Create()) key = sha.ComputeHash(Encoding.UTF8.GetBytes(KeyPhrase));
            byte[] iv = new byte[16];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(iv);
            using (Aes aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = key;
                aes.IV = iv;
                using (MemoryStream outMs = new MemoryStream())
                {
                    outMs.Write(iv, 0, iv.Length);
                    using (CryptoStream cs = new CryptoStream(outMs, aes.CreateEncryptor(), CryptoStreamMode.Write))
                    {
                        cs.Write(plain, 0, plain.Length);
                        cs.FlushFinalBlock();
                        return outMs.ToArray();
                    }
                }
            }
        }

        private static byte[] ReadZipEntryCapped(ZipArchiveEntry entry, long max)
        {
            using (Stream s = entry.Open())
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buf = new byte[65536];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + n > max) throw new Exception("条目超过单文件上限（128 MiB）：" + entry.FullName);
                    ms.Write(buf, 0, n);
                }
                return ms.ToArray();
            }
        }

        /** 按 docs/xprplugin-format.md 构造 .xprplugin（AES-256-CBC 加密 payload）。 */
        private static byte[] BuildXprPackage(string id, string name, string version, bool isServer,
                                              byte[] manifest, List<KeyValuePair<string, byte[]>> files)
        {
            if (!IsValidId(id)) throw new Exception("插件清单 id 非法：" + id);
            if (Encoding.UTF8.GetByteCount(name ?? "") > 64) throw new Exception("pluginName 超过 64 字节");
            if (Encoding.UTF8.GetByteCount(version ?? "") > 32) throw new Exception("pluginVersion 超过 32 字节");
            if (files.Count == 0 || files.Count > MaxFileCount) throw new Exception("文件数超出范围：" + files.Count);

            long total = 12;
            HashSet<string> fold = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, byte[]> f in files)
            {
                if (!IsSafePath(f.Key)) throw new Exception("路径非法：" + f.Key);
                if (f.Value.Length > MaxSingleFileBytes) throw new Exception("单文件超过上限（128 MiB）：" + f.Key);
                if (!fold.Add(f.Key)) throw new Exception("路径重复（大小写不敏感）：" + f.Key);
                int plen = Encoding.UTF8.GetByteCount(f.Key);
                if (plen > 1024) throw new Exception("路径过长：" + f.Key);
                total += 2 + plen + 4 + f.Value.Length;
            }
            if (total > MaxArchiveBytes) throw new Exception("归档超过上限（256 MiB）");

            byte[] archive;
            using (MemoryStream arch = new MemoryStream((int)total))
            {
                byte[] amagic = Encoding.ASCII.GetBytes("XARCH1\0\0");
                arch.Write(amagic, 0, 8);
                byte[] tmp4 = new byte[4];
                PutU32(tmp4, 0, (uint)files.Count);
                arch.Write(tmp4, 0, 4);
                foreach (KeyValuePair<string, byte[]> f in files)
                {
                    byte[] pb = Encoding.UTF8.GetBytes(f.Key);
                    byte[] two = new byte[2];
                    two[0] = (byte)(pb.Length & 0xff);
                    two[1] = (byte)((pb.Length >> 8) & 0xff);
                    arch.Write(two, 0, 2);
                    arch.Write(pb, 0, pb.Length);
                    PutU32(tmp4, 0, (uint)f.Value.Length);
                    arch.Write(tmp4, 0, 4);
                    arch.Write(f.Value, 0, f.Value.Length);
                }
                archive = arch.ToArray();
            }
            byte[] payload = EncryptPayload(ZlibCompress(archive));
            if (payload.LongLength > MaxPayloadBytes) throw new Exception("payloadSize 超过上限（256 MiB）");

            byte[] h = new byte[HeaderSize];
            Array.Copy(Encoding.ASCII.GetBytes("XPRPLUG\0"), 0, h, 0, 8);
            PutU32(h, OffFormatVersion, 1);
            PutU32(h, OffHeaderSize, HeaderSize);
            PutU32(h, OffFlags, (uint)((isServer ? 1 : 0) | 2));
            PutU32(h, OffArchiveSize, (uint)archive.Length);
            PutU32(h, OffPayloadOffset, HeaderSize);
            PutU32(h, OffPayloadSize, (uint)(payload.Length & 0xffffffffL));
            PutU32(h, OffPayloadSize + 4, (uint)((ulong)payload.Length >> 32));
            Array.Copy(Sha256(payload), 0, h, OffPayloadSha, 32);
            PutU32(h, 68, 1); // archiveVersion
            WriteFixed(h, OffPluginId, 64, id);
            WriteFixed(h, OffPluginName, 64, name);
            WriteFixed(h, OffPluginVersion, 32, version);
            Array.Copy(Sha256(manifest), 0, h, OffManifestSha, 32);
            PutU32(h, OffFileCount, (uint)files.Count);
            PutU32(h, OffHeaderCrc, Crc32(h, OffHeaderCrc));
            byte[] result = new byte[HeaderSize + payload.Length];
            Array.Copy(h, 0, result, 0, HeaderSize);
            Array.Copy(payload, 0, result, HeaderSize, payload.Length);
            return result;
        }

        /**
         * 旧式 zip 载荷 → .xprplugin 字节列表（不执行任何东西）。
         *  1) zip 根目录含 plugin.json / server-plugin.json：整个根目录视为一个插件目录（如 TYCHAT_HUB_PAYLOAD）
         *  2) 否则查找 ExPlugin/<id>/ 与 ExPlugin/hub/ServerExPlugin/<id>/ 中含清单的目录，各转一个包
         *     （如客户端安装器 TYCHAT_PAYLOAD 中内置的插件）
         *  转换遵循 xprpack 的打包规则与输入上限；生成的包为加密 payload，最后用 ReadInfo 自校验。
         */
        internal static List<byte[]> ConvertZipPayload(byte[] zipBytes, out List<string> errors)
        {
            errors = new List<string>();
            List<byte[]> outList = new List<byte[]>();
            try
            {
                using (MemoryStream ms = new MemoryStream(zipBytes))
                using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Read, false))
                {
                    if (zip.Entries.Count > MaxFileCount)
                    {
                        errors.Add("zip 条目数超过上限（" + MaxFileCount + "）");
                        return outList;
                    }
                    Dictionary<string, ZipArchiveEntry> entries =
                        new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
                    HashSet<string> fold = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (ZipArchiveEntry e in zip.Entries)
                    {
                        string ep = e.FullName;
                        if (ep.EndsWith("/")) continue; // 目录条目
                        if (!IsSafePath(ep))
                        {
                            errors.Add("zip 含不安全路径：" + ep);
                            return outList;
                        }
                        if (!fold.Add(ep))
                        {
                            errors.Add("zip 含重复路径（大小写不敏感）：" + ep);
                            return outList;
                        }
                        entries[ep] = e;
                    }

                    SortedSet<string> roots = new SortedSet<string>(StringComparer.Ordinal);
                    if (entries.ContainsKey("plugin.json") || entries.ContainsKey("server-plugin.json"))
                    {
                        roots.Add("");
                    }
                    else
                    {
                        // 任意前导前缀下的 ExPlugin 插件目录：.../ExPlugin/<id>/(plugin|server-plugin).json
                        // 或 .../ExPlugin/hub/ServerExPlugin/<id>/(plugin|server-plugin).json
                        // （旧版 TYCHAT_PAYLOAD 的 zip 条目带 hat/dist/TYChat/ 这类应用前缀）
                        foreach (string rel in entries.Keys)
                        {
                            string[] segs = rel.Split('/');
                            int len = segs.Length;
                            if (len < 2) continue;
                            string leaf = segs[len - 1];
                            if (leaf != "plugin.json" && leaf != "server-plugin.json") continue;
                            string[] rootSegs = new string[len - 1];
                            Array.Copy(segs, rootSegs, len - 1);
                            string rootPath = string.Join("/", rootSegs);
                            if (len >= 3 && segs[len - 3] == "ExPlugin")
                                roots.Add(rootPath);
                            else if (len >= 5 && segs[len - 5] == "ExPlugin" && segs[len - 4] == "hub" &&
                                     segs[len - 3] == "ServerExPlugin")
                                roots.Add(rootPath);
                        }
                    }
                    if (roots.Count == 0)
                    {
                        errors.Add("zip 中没有插件目录（需要 plugin.json 或 server-plugin.json）");
                        return outList;
                    }

                    foreach (string root in roots)
                    {
                        string prefix = root.Length == 0 ? "" : root + "/";
                        List<KeyValuePair<string, ZipArchiveEntry>> items =
                            new List<KeyValuePair<string, ZipArchiveEntry>>();
                        HashSet<string> relSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        long estTotal = 12;
                        bool ok = true;
                        string rootLabel = root.Length == 0 ? "根目录" : root;
                        foreach (KeyValuePair<string, ZipArchiveEntry> kv in entries)
                        {
                            string rel = kv.Key;
                            if (prefix.Length > 0 && !rel.StartsWith(prefix, StringComparison.Ordinal)) continue;
                            string inRoot = prefix.Length == 0 ? rel : rel.Substring(prefix.Length);
                            bool skip = false;
                            foreach (string seg in inRoot.Split('/'))
                                if (seg.StartsWith(".")) { skip = true; break; }
                            if (skip) continue;
                            if (inRoot == "settings" || inRoot.StartsWith("settings/", StringComparison.Ordinal)) continue;
                            if (!IsSafePath(inRoot))
                            {
                                errors.Add(rootLabel + "：路径非法：" + inRoot);
                                ok = false;
                                continue;
                            }
                            if (!relSet.Add(inRoot))
                            {
                                errors.Add(rootLabel + "：重复路径（大小写不敏感）：" + inRoot);
                                ok = false;
                                continue;
                            }
                            ZipArchiveEntry ze = kv.Value;
                            if (ze.Length > MaxSingleFileBytes)
                            {
                                errors.Add(rootLabel + "：文件超过单文件上限（128 MiB）：" + inRoot);
                                ok = false;
                                continue;
                            }
                            if (items.Count >= MaxFileCount || estTotal + ze.Length > MaxArchiveBytes)
                            {
                                errors.Add(rootLabel + "：超过归档上限（文件数/256 MiB）");
                                ok = false;
                                break;
                            }
                            estTotal += 2 + Encoding.UTF8.GetByteCount(inRoot) + 4 + ze.Length;
                            items.Add(new KeyValuePair<string, ZipArchiveEntry>(inRoot, ze));
                        }
                        if (!ok) continue;

                        foreach (KeyValuePair<string, ZipArchiveEntry> kv in items)
                        {
                            string[] segs = kv.Key.Split('/');
                            for (int i = 1; i < segs.Length; i++)
                            {
                                if (relSet.Contains(string.Join("/", segs, 0, i)))
                                {
                                    errors.Add(rootLabel + "：路径冲突（文件与目录同名）：" + kv.Key);
                                    ok = false;
                                    break;
                                }
                            }
                            if (!ok) break;
                        }
                        if (!ok) continue;

                        List<KeyValuePair<string, byte[]>> files = new List<KeyValuePair<string, byte[]>>();
                        try
                        {
                            foreach (KeyValuePair<string, ZipArchiveEntry> kv in items)
                                files.Add(new KeyValuePair<string, byte[]>(kv.Key, ReadZipEntryCapped(kv.Value, MaxSingleFileBytes)));
                        }
                        catch (Exception ex)
                        {
                            errors.Add(rootLabel + "：解压失败：" + ex.Message);
                            continue;
                        }

                        byte[] manifest = null;
                        string manifestName = null;
                        foreach (KeyValuePair<string, byte[]> f in files)
                            if (f.Key == "plugin.json") { manifest = f.Value; manifestName = "plugin.json"; break; }
                        if (manifest == null)
                            foreach (KeyValuePair<string, byte[]> f in files)
                                if (f.Key == "server-plugin.json") { manifest = f.Value; manifestName = "server-plugin.json"; break; }
                        if (manifest == null)
                        {
                            errors.Add(rootLabel + "：缺少 plugin.json / server-plugin.json");
                            continue;
                        }

                        string json = Encoding.UTF8.GetString(manifest);
                        string id = ExtractJsonString(json, "id");
                        string name = ExtractJsonString(json, "name");
                        string version = ExtractJsonString(json, "version");
                        if (name.Length == 0) name = id;
                        if (!IsValidId(id))
                        {
                            errors.Add(rootLabel + "：插件清单 id 非法：" + id);
                            continue;
                        }
                        files.Sort(delegate(KeyValuePair<string, byte[]> a, KeyValuePair<string, byte[]> b)
                        {
                            return string.CompareOrdinal(a.Key, b.Key);
                        });
                        try
                        {
                            byte[] pkg = BuildXprPackage(id, name, version, manifestName == "server-plugin.json", manifest, files);
                            ReadInfo(pkg); // 自校验
                            outList.Add(pkg);
                        }
                        catch (Exception ex)
                        {
                            errors.Add(rootLabel + "：" + ex.Message);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add("无法解析 zip 载荷：" + ex.Message);
            }
            return outList;
        }
    }

    // =======================================================================
    // 插件安装器（.exe）识别与统一导入：不执行被识别的 exe，只读 manifest 资源
    // =======================================================================

    internal sealed class EmbeddedPackage
    {
        public string Source = "";
        public byte[] Bytes;
        public PackageInfo Info;
    }

    internal sealed class ImportOutcome
    {
        public List<string> Imported = new List<string>();
        public List<string> Errors = new List<string>();
    }

    internal static class InstallerReader
    {
        private const long MaxInstallerFileBytes = 512L * 1024 * 1024;
        private const int MaxResourceCount = 64;
        private const long MaxResourceBytes = 256L * 1024 * 1024;
        // .NET（Core）已移除 ReflectionOnlyLoad（.NET Framework 专用）。
        // 改为用 System.Reflection.Metadata 只读 PE 元数据里的嵌入资源：不加载程序集，也不执行代码。
        /**
         * 单文件（.NET bundle：自包含或框架依赖）识别：扫描 exe 中内嵌的托管 PE（MZ → PE 头 → 节表大小 → ReadEmbeddedResources），
         * 找含 .xprplugin / zip 载荷资源的那个（即单文件内嵌的 *Setup.dll）。bundle 不压缩时字节原样。
         * 只读 PE 元数据，不加载程序集、不执行代码。
         */
        private static Dictionary<string, byte[]> ReadEmbeddedManagedResources(byte[] raw)
        {
            int tried = 0;
            for (int pos = 0; pos + 64 < raw.Length; pos++)
            {
                if (raw[pos] != 0x4D || raw[pos + 1] != 0x5A) continue;
                int lfanew = BitConverter.ToInt32(raw, pos + 0x3C);
                if (lfanew < 0x40) continue;
                long p64 = (long)pos + lfanew;
                if (p64 + 24 > raw.Length) continue;
                int p = (int)p64;
                if (raw[p] != 'P' || raw[p + 1] != 'E' || raw[p + 2] != 0 || raw[p + 3] != 0) continue;
                int nsec = BitConverter.ToUInt16(raw, p + 6);
                int optSize = BitConverter.ToUInt16(raw, p + 20);
                if (nsec <= 0 || nsec > 96) continue;
                long secStart = p64 + 24 + optSize;
                if (secStart + nsec * 40L > raw.Length) continue;
                long end = 0;
                for (int i = 0; i < nsec; i++)
                {
                    int sh = (int)(secStart + i * 40L);
                    int rawPtr = BitConverter.ToInt32(raw, sh + 20);
                    int rawSize = BitConverter.ToInt32(raw, sh + 16);
                    if (rawPtr < 0 || rawSize <= 0) continue;
                    long e = (long)rawPtr + rawSize;
                    if (e > end) end = e;
                }
                if (end <= 0 || end > MaxInstallerFileBytes || pos + end > raw.Length) continue;
                if (++tried > 64) break;
                byte[] slice = new byte[(int)end];
                Array.Copy(raw, pos, slice, 0, (int)end);
                Dictionary<string, byte[]> res;
                try { res = ReadEmbeddedResources(slice); } catch { res = null; }
                pos += (int)end - 1; // 跳过该内嵌 PE 内部，避免在其里继续找 MZ
                if (res == null || res.Count == 0) continue;
                bool hasPayload = false;
                foreach (KeyValuePair<string, byte[]> kv in res)
                {
                    if (XprPackage.HasXprMagic(kv.Value) || XprPackage.HasZipMagic(kv.Value)) { hasPayload = true; break; }
                }
                if (hasPayload) return res;
            }
            return null;
        }

        /**
         * 伴生程序集定位：.NET（Core）apphost exe（.NET 8 / .NET 10 实测）内嵌其主程序集 dll 名（如 TYChatSetup.dll / HubSetup.dll）；
         * 在同目录找该 dll（只读 PE 元数据取其嵌入资源）。找不到时回退同名 .dll。
         */
        private static Dictionary<string, byte[]> ReadCompanionResources(string exePath, byte[] exeRaw)
        {
            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(exePath));
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
                var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int scanned = 0;
                // 从 apphost 字节里提取 ASCII 的 *.dll 名字（跳过系统 dll：同目录不存在自然过滤）
                for (int i = 0; i + 4 <= exeRaw.Length; i++)
                {
                    if (exeRaw[i] != '.') continue;
                    if (i + 4 > exeRaw.Length || exeRaw[i + 1] != (byte)'d' || exeRaw[i + 2] != (byte)'l' || exeRaw[i + 3] != (byte)'l')
                        continue;
                    int s = i - 1;
                    while (s >= 0 && IsDllNameChar(exeRaw[s])) s--;
                    s++;
                    if (i + 4 - s < 5 || i + 4 - s > 80) continue;
                    string name = System.Text.Encoding.ASCII.GetString(exeRaw, s, i + 4 - s);
                    if (!tried.Add(name)) continue;
                    string candidate = Path.Combine(dir, name);
                    if (!File.Exists(candidate)) continue;
                    if (++scanned > 12) break;
                    var fi = new FileInfo(candidate);
                    if (fi.Length <= 0 || fi.Length > MaxInstallerFileBytes) continue;
                    byte[] dllRaw = File.ReadAllBytes(candidate);
                    Dictionary<string, byte[]> res = ReadEmbeddedResources(dllRaw);
                    if (res != null && res.Count > 0)
                    {
                        bool hasPayload = false;
                        foreach (KeyValuePair<string, byte[]> kv in res)
                        {
                            if (XprPackage.HasXprMagic(kv.Value) || XprPackage.HasZipMagic(kv.Value)) { hasPayload = true; break; }
                        }
                        if (hasPayload) return res;
                    }
                }
                // 回退：同名 .dll
                string same = Path.ChangeExtension(Path.GetFullPath(exePath), ".dll");
                if (File.Exists(same) && !tried.Contains(Path.GetFileName(same)))
                {
                    var fi = new FileInfo(same);
                    if (fi.Length > 0 && fi.Length <= MaxInstallerFileBytes)
                    {
                        Dictionary<string, byte[]> res = ReadEmbeddedResources(File.ReadAllBytes(same));
                        if (res != null && res.Count > 0) return res;
                    }
                }
            }
            catch
            {
                // 伴生识别失败按「未识别」处理
            }
            return null;
        }

        private static bool IsDllNameChar(byte b)
        {
            return (b >= (byte)'a' && b <= (byte)'z') || (b >= (byte)'A' && b <= (byte)'Z')
                || (b >= (byte)'0' && b <= (byte)'9') || b == (byte)'_' || b == (byte)'-' || b == (byte)'.';
        }

        private static Dictionary<string, byte[]> ReadEmbeddedResources(byte[] raw)
        {
            using (var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(raw)))
            {
                if (!pe.HasMetadata) return null;
                var md = pe.GetMetadataReader();
                var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                int rva = pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress;
                if (rva == 0) return result;
                // 资源 RVA → 所在 section 的原始文件偏移（PointerToRawData + 节内偏移），
                // 再用整个镜像的 PEMemoryBlock 按文件偏移取内容（GetSectionData 返回的是整节数据）
                int resFileOffset = -1;
                foreach (var sh in pe.PEHeaders.SectionHeaders)
                {
                    if (rva >= sh.VirtualAddress && rva < sh.VirtualAddress + Math.Max(sh.VirtualSize, sh.SizeOfRawData))
                    {
                        resFileOffset = sh.PointerToRawData + (rva - sh.VirtualAddress);
                        break;
                    }
                }
                if (resFileOffset < 0) throw new Exception("找不到资源目录所在的 PE 节");
                var image = pe.GetEntireImage();
                var entries = new List<KeyValuePair<string, long>>();
                foreach (var handle in md.ManifestResources)
                {
                    var mr = md.GetManifestResource(handle);
                    if (!mr.Implementation.IsNil) continue; // 只取嵌入 PE 的资源（排除链接到外部文件的）
                    // ManifestResource 只有 Offset（相对 Resources 目录），大小要由相邻条目/目录总长推导
                    entries.Add(new KeyValuePair<string, long>(md.GetString(mr.Name), mr.Offset));
                }
                entries.Sort((a, b) => a.Value.CompareTo(b.Value));
                long total = pe.PEHeaders.CorHeader.ResourcesDirectory.Size;
                for (int i = 0; i < entries.Count; i++)
                {
                    long start = entries[i].Value;
                    long end = i + 1 < entries.Count ? entries[i + 1].Value : total;
                    long size = end - start;
                    if (size < 4)
                    {
                        throw new Exception("资源 " + entries[i].Key + " 数据头不完整");
                    }
                    // 嵌入资源格式：4 字节小端长度 + 实际数据（与 .NET Framework Assembly.GetManifestResourceStream 一致）
                    var hdr = image.GetContent((int)(resFileOffset + start), 4);
                    byte[] hb = new byte[4];
                    hdr.CopyTo(hb);
                    int declared = BitConverter.ToInt32(hb, 0);
                    if (declared < 0 || declared > MaxResourceBytes || declared > size - 4)
                    {
                        throw new Exception("资源 " + entries[i].Key + " 长度非法（" + declared + "，可用 " + (size - 4) + "）");
                    }
                    var content = image.GetContent((int)(resFileOffset + start + 4), declared);
                    byte[] bytes = new byte[content.Length];
                    content.CopyTo(bytes);
                    result[entries[i].Key] = bytes;
                }
                return result;
            }
        }

        private static byte[] ReadCapped(Stream s, long max, string label)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buf = new byte[65536];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + n > max) throw new Exception(label + " 超过读取上限（" + max + " 字节）");
                    ms.Write(buf, 0, n);
                }
                return ms.ToArray();
            }
        }

        /**
         * 从 .NET 程序集 exe 的 manifest 资源里识别插件包（不执行 exe）：
         *  - 资源以 XPRPLUG 魔数开头 → 直接作为 .xprplugin（走 XprPackage.ReadInfo 全校验）；
         *  - 资源是 zip → 按 ConvertZipPayload 转换旧式插件目录 zip（根插件目录 / ExPlugin 下的内置插件）。
         */
        internal static List<EmbeddedPackage> Read(string exePath, out List<string> errors)
        {
            errors = new List<string>();
            List<EmbeddedPackage> packages = new List<EmbeddedPackage>();
            FileInfo fi = new FileInfo(exePath);
            if (fi.Length > MaxInstallerFileBytes)
            {
                errors.Add("安装器文件过大（上限 512 MiB）：" + fi.Length);
                return packages;
            }
            byte[] raw = File.ReadAllBytes(exePath);
            if (!(raw.Length >= 2 && raw[0] == 'M' && raw[1] == 'Z'))
            {
                errors.Add("不是可识别的插件安装器（不是 PE/.NET 程序集）");
                return packages;
            }
            Dictionary<string, byte[]> resources;
            try { resources = ReadEmbeddedResources(raw); }
            catch (Exception ex)
            {
                errors.Add("不是可识别的插件安装器（读取内嵌资源失败）：" + ex.Message);
                return packages;
            }
            if (resources == null || resources.Count == 0)
            {
                // .NET（Core）安装器（.NET 8 / .NET 10）：exe 是 apphost（无托管元数据），payload 嵌在同目录伴生的 *Setup.dll 里
                // （exe 内嵌其主程序集 dll 名；只读 PE 元数据，不加载程序集、不执行代码）
                resources = ReadCompanionResources(exePath, raw);
                if (resources == null || resources.Count == 0)
                {
                    // 自包含单文件（.NET bundle）：payload 在 bundle 内嵌的 *Setup.dll 托管资源里
                    // （bundle 未压缩；只读内嵌 PE 元数据，不加载、不执行）
                    resources = ReadEmbeddedManagedResources(raw);
                }
                if (resources == null || resources.Count == 0)
                {
                    errors.Add("不是可识别的插件安装器（PE 中没有 .NET 元数据；同目录无伴生 *Setup.dll；单文件 bundle 中也未找到内嵌插件包）");
                    return packages;
                }
            }
            if (resources.Count > MaxResourceCount)
            {
                errors.Add("安装器资源数超过上限（" + MaxResourceCount + "）");
                return packages;
            }
            foreach (KeyValuePair<string, byte[]> kv in resources)
            {
                string name = kv.Key;
                byte[] data = kv.Value;
                if (XprPackage.HasXprMagic(data))
                {
                    try
                    {
                        PackageInfo info = XprPackage.ReadInfo(data);
                        packages.Add(new EmbeddedPackage { Source = name, Bytes = data, Info = info });
                    }
                    catch (Exception ex)
                    {
                        errors.Add("资源 " + name + "：不是有效的 .xprplugin：" + ex.Message);
                    }
                    continue;
                }
                if (XprPackage.HasZipMagic(data))
                {
                    bool legacyName = name == "TYCHAT_PAYLOAD" || name == "TYCHAT_HUB_PAYLOAD";
                    List<string> zerrs = new List<string>();
                    List<byte[]> converted = new List<byte[]>();
                    try { converted = XprPackage.ConvertZipPayload(data, out zerrs); }
                    catch (Exception ex) { zerrs.Add(ex.Message); }
                    foreach (byte[] pkg in converted)
                    {
                        try
                        {
                            PackageInfo info = XprPackage.ReadInfo(pkg);
                            packages.Add(new EmbeddedPackage { Source = name, Bytes = pkg, Info = info });
                        }
                        catch (Exception ex)
                        {
                            zerrs.Add("转换后的包校验失败：" + ex.Message);
                        }
                    }
                    if (zerrs.Count > 0)
                    {
                        foreach (string e in zerrs) errors.Add("资源 " + name + "：" + e);
                    }
                    else if (converted.Count == 0 && legacyName)
                    {
                        errors.Add("资源 " + name + "：未找到可转换的插件目录（需要 plugin.json / server-plugin.json）");
                    }
                    continue;
                }
            }
            if (packages.Count == 0 && errors.Count == 0)
                errors.Add("不是可识别的插件安装器（没有内嵌 .xprplugin 或插件目录 zip）");
            return packages;
        }
    }

    internal static class PluginImporter
    {
        internal static byte[] ReadHead(string path, int n)
        {
            using (FileStream fs = File.OpenRead(path))
            {
                byte[] buf = new byte[n];
                int got = 0;
                while (got < n)
                {
                    int r = fs.Read(buf, got, n - got);
                    if (r <= 0) break;
                    got += r;
                }
                byte[] outBytes = new byte[got];
                Array.Copy(buf, outBytes, got);
                return outBytes;
            }
        }

        /** 按内容分派导入：XPRPLUG → 单包；zip → .zipx；PE(.NET) → 插件安装器；覆盖导入会备份。 */
        internal static ImportOutcome ImportFile(string path)
        {
            ImportOutcome o = new ImportOutcome();
            if (!File.Exists(path)) throw new Exception("文件不存在：" + path);
            byte[] head = ReadHead(path, 8);
            if (XprPackage.HasXprMagic(head))
            {
                byte[] bytes = File.ReadAllBytes(path);
                PackageInfo info = XprPackage.ReadInfo(bytes);
                PluginLibrary.Import(bytes, true);
                o.Imported.Add(info.Id + " " + info.Version);
                return o;
            }
            if (XprPackage.HasZipMagic(head))
            {
                List<string> errs = new List<string>();
                int n = PluginLibrary.ImportZipx(path, errs);
                o.Imported.Add(n + " 个 .zipx 插件");
                o.Errors.AddRange(errs);
                return o;
            }
            if (head.Length >= 2 && head[0] == 'M' && head[1] == 'Z')
            {
                List<string> readErrors;
                List<EmbeddedPackage> pkgs = InstallerReader.Read(path, out readErrors);
                o.Errors.AddRange(readErrors);
                foreach (EmbeddedPackage p in pkgs)
                {
                    try
                    {
                        PluginLibrary.Import(p.Bytes, true);
                        o.Imported.Add(p.Info.Id + " " + p.Info.Version);
                    }
                    catch (Exception ex)
                    {
                        o.Errors.Add(p.Info.Id + "：" + ex.Message);
                    }
                }
                return o;
            }
            throw new Exception("不是受支持的插件包或插件安装器：" + Path.GetFileName(path));
        }
    }

    // =======================================================================
    // 定位主程序安装目录
    // =======================================================================

    internal static class AppLocator
    {
        private const string AppUninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\TYChat";

        public static string FromRegistry()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(AppUninstallKey))
                {
                    if (key != null)
                    {
                        string loc = key.GetValue("InstallLocation") as string;
                        if (IsValidAppDir(loc)) return loc;
                    }
                }
            }
            catch { }

            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\TYChat"))
                {
                    if (key != null)
                    {
                        string loc = key.GetValue("InstallDir") as string;
                        if (IsValidAppDir(loc)) return loc;
                    }
                }
            }
            catch { }

            return null;
        }

        public static string FromDefaultPaths()
        {
            string[] candidates = new string[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TYChat"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "TYChat"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "TYChat"),
            };
            foreach (string c in candidates)
            {
                if (IsValidAppDir(c)) return c;
            }
            return null;
        }

        /// <summary>正在运行的 tychat.exe 所在目录</summary>
        public static string FromRunningProcess()
        {
            try
            {
                Process[] ps = Process.GetProcessesByName("tychat");
                foreach (Process p in ps)
                {
                    try
                    {
                        string exe = p.MainModule.FileName;
                        string dir = Path.GetDirectoryName(exe);
                        if (IsValidAppDir(dir)) return dir;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
            return null;
        }

        public static string Locate()
        {
            string d = FromRegistry();
            if (d != null) return d;
            d = FromDefaultPaths();
            if (d != null) return d;
            d = FromRunningProcess();
            if (d != null) return d;
            return null;
        }

        public static bool IsValidAppDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            try
            {
                return File.Exists(Path.Combine(dir, "tychat.exe"));
            }
            catch { return false; }
        }
    }

    // =======================================================================
    // 第三方插件库：导入到 %APPDATA%\TYChat\PluginLibrary\<id>\
    // =======================================================================

    internal sealed class LibPlugin
    {
        public string Id = "";
        public string Name = "";
        public string Version = "";
        public string Kind = "client"; // client / server
        public string Dir = "";
    }

    internal static class PluginLibrary
    {
        public static string RootDir()
        {
            // 管理器自己的插件库目录：<exe 所在目录>\PluginLibrary（导入到“它自己的目录”）
            string exeDir = AppContext.BaseDirectory;
            return Path.Combine(exeDir, "PluginLibrary");
        }

        public static List<LibPlugin> List()
        {
            List<LibPlugin> outList = new List<LibPlugin>();
            string root = RootDir();
            if (!Directory.Exists(root)) return outList;

            foreach (string dir in Directory.GetDirectories(root))
            {
                string dirName = Path.GetFileName(dir);
                if (dirName.StartsWith(".")) continue;

                string clientManifest = Path.Combine(dir, "plugin.json");
                string serverManifest = Path.Combine(dir, "server-plugin.json");
                bool isServer = !File.Exists(clientManifest) && File.Exists(serverManifest);
                string manifest = File.Exists(clientManifest) ? clientManifest
                                : (File.Exists(serverManifest) ? serverManifest : null);
                if (manifest == null) continue;

                string json;
                try { json = File.ReadAllText(manifest, Encoding.UTF8); } catch { continue; }

                LibPlugin p = new LibPlugin();
                p.Id = XprPackage.ExtractJsonString(json, "id");
                if (p.Id.Length == 0) p.Id = dirName;
                p.Name = XprPackage.ExtractJsonString(json, "name");
                if (p.Name.Length == 0) p.Name = p.Id;
                p.Version = XprPackage.ExtractJsonString(json, "version");
                p.Kind = isServer ? "server" : "client";
                p.Dir = dir;
                outList.Add(p);
            }

            outList.Sort(delegate(LibPlugin a, LibPlugin b)
            {
                return string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
            });
            return outList;
        }

        /** 从 .xprplugin 字节导入到插件库自己的目录（<root>\<id>\）。带签名但无效的包拒绝导入。 */
        public static PackageInfo Import(byte[] pkg, bool overwrite)
        {
            SigInfo sig = XprPackage.VerifySignature(pkg);
            if (sig.Signed && !sig.Valid)
                throw new Exception("签名无效（包可能被篡改），拒绝导入：" + sig.Reason);
            PackageInfo info0 = XprPackage.ReadInfo(pkg);
            string oldPkg = PackagePath(info0.Id);
            if (overwrite && File.Exists(oldPkg))
            {
                // 覆盖前把旧的原始包也备份到 .backups（回滚 /rollback 用）
                try { BackupPackage(info0.Id, File.ReadAllBytes(oldPkg)); } catch { }
            }
            PackageInfo info = XprPackage.Install(pkg, RootDir(), overwrite);
            // 同时保留原始 .xprplugin（导出 .zipx 集合时用）
            try { File.WriteAllBytes(PackagePath(info.Id), pkg); } catch { }
            if (sig.Signed && sig.Valid) RememberPublisher(sig.KeyId);
            return info;
        }

        /** 备份旧的原始 .xprplugin 到 .backups/<id>-<时间戳>.xprplugin（回滚用）。 */
        private static void BackupPackage(string id, byte[] pkgBytes)
        {
            string dir = Path.Combine(RootDir(), ".backups");
            Directory.CreateDirectory(dir);
            string baseName = id + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            string path = Path.Combine(dir, baseName + ".xprplugin");
            int n = 1;
            while (File.Exists(path)) path = Path.Combine(dir, baseName + "-" + (n++) + ".xprplugin");
            File.WriteAllBytes(path, pkgBytes);
        }

        /** 发布者公钥指纹（keyId）信任记录：PluginLibrary\.trusted-publishers.txt。 */
        public static string PublishersFile() { return Path.Combine(RootDir(), ".trusted-publishers.txt"); }

        public static void RememberPublisher(string keyId)
        {
            if (string.IsNullOrEmpty(keyId)) return;
            try
            {
                Directory.CreateDirectory(RootDir());
                if (!IsPublisherTrusted(keyId))
                    File.AppendAllText(PublishersFile(), keyId + " " + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + Environment.NewLine);
            }
            catch { }
        }

        public static bool IsPublisherTrusted(string keyId)
        {
            string f = PublishersFile();
            if (!File.Exists(f) || string.IsNullOrEmpty(keyId)) return false;
            foreach (string line in File.ReadAllLines(f))
            {
                string t = line.Trim();
                if (t.Length == 0) continue;
                int sp = t.IndexOf(' ');
                if ((sp < 0 ? t : t.Substring(0, sp)) == keyId) return true;
            }
            return false;
        }

        /** 回滚：从 .backups 取最新的 <id>-*.xprplugin 重新导入（会再备份当前版），返回还原后的 PackageInfo。 */
        public static PackageInfo Rollback(string id)
        {
            string dir = Path.Combine(RootDir(), ".backups");
            if (!Directory.Exists(dir)) throw new Exception("没有可回滚的备份：" + id);
            string[] files = Directory.GetFiles(dir, id + "-*.xprplugin");
            Array.Sort(files, StringComparer.Ordinal);
            if (files.Length == 0) throw new Exception("没有可回滚的备份：" + id);
            string pick = files[files.Length - 1];
            byte[] bytes = File.ReadAllBytes(pick);
            PackageInfo info = Import(bytes, true);
            try { File.Delete(pick); } catch { }
            return info;
        }

        /** 库中该插件原始包（<id>.xprplugin）的发布者 keyId；未签名/不存在返回 ""。 */
        public static string KeyIdOf(string id)
        {
            try
            {
                string p = PackagePath(id);
                if (!File.Exists(p)) return "";
                SigInfo s = XprPackage.VerifySignature(File.ReadAllBytes(p));
                return s.Signed && s.Valid ? s.KeyId : "";
            }
            catch { return ""; }
        }

        /** 插件库中保存的原始包路径：<root>\<id>.xprplugin */
        public static string PackagePath(string id)
        {
            return Path.Combine(RootDir(), id + ".xprplugin");
        }

        /**
         * 导入 .zipx 集合：标准 zip，内含若干 .xprplugin。
         * 逐个校验后导入到插件库（覆盖同名）。返回成功数；失败原因写入 errors。
         */
        public static int ImportZipx(string zipPath, List<string> errors)
        {
            int ok = 0;
            using (ZipArchive zip = ZipFile.OpenRead(zipPath))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string name = entry.Name;
                    if (!name.EndsWith(".xprplugin", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        byte[] bytes;
                        using (Stream s = entry.Open())
                        using (MemoryStream ms = new MemoryStream())
                        {
                            s.CopyTo(ms);
                            bytes = ms.ToArray();
                        }
                        Import(bytes, true);
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        if (errors != null) errors.Add(name + "：" + ex.Message);
                    }
                }
            }
            return ok;
        }

        /** 把插件库里的原始 .xprplugin 打包成 .zipx 集合。返回加入的文件数。 */
        public static int ExportZipx(string zipPath)
        {
            string root = RootDir();
            if (!Directory.Exists(root)) return 0;
            if (File.Exists(zipPath)) File.Delete(zipPath);
            int n = 0;
            using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (string file in Directory.GetFiles(root, "*.xprplugin"))
                {
                    zip.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
                    n++;
                }
            }
            return n;
        }

        /**
         * 从插件库复制安装到目标插件根目录（ExPlugin 或 ExPlugin\hub\ServerExPlugin）。
         * 覆盖前要求宿主未运行（见 EnsureHostStopped）并先备份旧目录到 .backups（保留）；
         * 失败时回滚旧目录。
         */
        public static void InstallFromLibrary(string id, string targetPluginBase, string libraryRoot)
        {
            string src = Path.Combine(libraryRoot, id);
            if (!Directory.Exists(src)) throw new Exception("插件库里没有 " + id);

            string dst = Path.Combine(targetPluginBase, id);
            bool overwrite = Directory.Exists(dst);
            if (overwrite) EnsureHostStopped(targetPluginBase);

            Directory.CreateDirectory(targetPluginBase);
            string staging = Path.Combine(targetPluginBase, ".staging-" + Guid.NewGuid().ToString("N"));
            string old = null;
            try
            {
                CopyDir(src, staging);
                if (overwrite)
                {
                    XprPackage.BackupDir(dst, targetPluginBase, id);
                    old = dst + ".old-" + Guid.NewGuid().ToString("N");
                    Directory.Move(dst, old);
                }
                try
                {
                    Directory.Move(staging, dst);
                }
                catch
                {
                    if (old != null && !Directory.Exists(dst)) Directory.Move(old, dst);
                    throw;
                }
                if (old != null) TryDeleteDir(old);
            }
            finally
            {
                TryDeleteDir(staging);
            }
        }

        /** 覆盖安装前确认宿主（TYChat 客户端 / Hub 的 node 进程）未在运行。 */
        private static void EnsureHostStopped(string targetPluginBase)
        {
            string trimmed = targetPluginBase.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(trimmed);
            if (!string.Equals(leaf, "ServerExPlugin", StringComparison.OrdinalIgnoreCase))
            {
                Process[] clients = Process.GetProcessesByName("tychat");
                try
                {
                    if (clients.Length > 0)
                        throw new Exception("TYChat 正在运行，请先退出 TYChat（含已启用的插件）后再覆盖安装");
                }
                finally
                {
                    foreach (Process p in clients) p.Dispose();
                }
                return;
            }

            string hubDir = Path.GetDirectoryName(trimmed);
            Process[] nodes = Process.GetProcessesByName("node");
            try
            {
                foreach (Process p in nodes)
                {
                    bool running = false;
                    try
                    {
                        string exe = p.MainModule.FileName;
                        running = !string.IsNullOrEmpty(exe) &&
                                  exe.StartsWith(hubDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    }
                    catch
                    {
                        running = false; // 读不到其它进程路径（权限等）时忽略
                    }
                    if (running)
                        throw new Exception("TYChat Hub 正在运行（" + hubDir + "），请先停止 Hub 后再覆盖安装");
                }
            }
            finally
            {
                foreach (Process p in nodes) p.Dispose();
            }
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        public static void CopyDir(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.GetFiles(from))
            {
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
            }
            foreach (string dir in Directory.GetDirectories(from))
            {
                CopyDir(dir, Path.Combine(to, Path.GetFileName(dir)));
            }
        }

        public static void Remove(string id)
        {
            string dir = Path.Combine(RootDir(), id);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            string pkg = PackagePath(id);
            if (File.Exists(pkg)) File.Delete(pkg);
        }
    }

    // =======================================================================
    // 界面
    // =======================================================================

    internal sealed class MainForm : Form
    {
        private TextBox m_dirBox;
        private Label m_dirStatus;
        private ListView m_list;
        private Label m_hint;
        private Button m_importBtn;
        private Button m_searchBtn;
        private Button m_browseBtn;
        private Button m_exitBtn;
        private ListView m_libList;
        private Button m_sourceBtn, m_checkBtn, m_updateBtn, m_rollbackBtn;
        private Button m_importPkgBtn;
        private Button m_importZipxBtn;
        private Button m_exportZipxBtn;
        private Button m_toClientBtn;
        private Button m_toServerBtn;
        private Button m_removeLibBtn;
        private readonly Dictionary<string, PackageInfo> m_pkgInfo = new Dictionary<string, PackageInfo>();
        private readonly Dictionary<string, byte[]> m_pkgBytes = new Dictionary<string, byte[]>();

        public MainForm()
        {
            Text = "TYChat 官方插件安装管理器";
            Font = SystemFonts.MessageBoxFont;
            ClientSize = new Size(760, 580);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = true;

            // ---- 安装目录 ----
            Label dirLabel = new Label();
            dirLabel.Text = "TYChat 安装目录：";
            dirLabel.Location = new Point(16, 22);
            dirLabel.AutoSize = true;
            Controls.Add(dirLabel);

            m_dirBox = new TextBox();
            m_dirBox.Location = new Point(130, 18);
            m_dirBox.Width = 420;
            m_dirBox.ReadOnly = false;
            m_dirBox.TextChanged += delegate { RefreshDirStatus(); };
            Controls.Add(m_dirBox);

            m_searchBtn = new Button();
            m_searchBtn.Text = "自动搜索";
            m_searchBtn.Location = new Point(560, 16);
            m_searchBtn.Width = 88;
            m_searchBtn.Click += OnAutoSearch;
            Controls.Add(m_searchBtn);

            m_browseBtn = new Button();
            m_browseBtn.Text = "浏览…";
            m_browseBtn.Location = new Point(654, 16);
            m_browseBtn.Width = 88;
            m_browseBtn.Click += OnBrowse;
            Controls.Add(m_browseBtn);

            m_dirStatus = new Label();
            m_dirStatus.Location = new Point(130, 46);
            m_dirStatus.AutoSize = true;
            m_dirStatus.ForeColor = Color.Gray;
            Controls.Add(m_dirStatus);

            // ---- 官方插件列表 ----
            Label listLabel = new Label();
            listLabel.Text = "内置的官方插件：";
            listLabel.Location = new Point(16, 78);
            listLabel.AutoSize = true;
            Controls.Add(listLabel);

            m_list = new ListView();
            m_list.Location = new Point(16, 98);
            m_list.Size = new Size(726, 200);
            m_list.View = View.Details;
            m_list.CheckBoxes = true;
            m_list.FullRowSelect = true;
            m_list.GridLines = false;
            m_list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            m_list.Columns.Add("插件", 170);
            m_list.Columns.Add("版本", 90);
            m_list.Columns.Add("状态", 110);
            m_list.Columns.Add("说明", 340);
            Controls.Add(m_list);

            m_importBtn = new Button();
            m_importBtn.Text = "导入选中插件";
            m_importBtn.Location = new Point(16, 306);
            m_importBtn.Width = 130;
            m_importBtn.Click += OnImport;
            Controls.Add(m_importBtn);

            m_hint = new Label();
            m_hint.Location = new Point(160, 311);
            m_hint.AutoSize = true;
            m_hint.ForeColor = Color.DimGray;
            m_hint.Text = "找到安装目录后，勾选要导入的插件。";
            Controls.Add(m_hint);

            // ---- 第三方插件（导入到插件库，再安装到客户端/服务端）----
            Label libLabel = new Label();
            libLabel.Text = "第三方插件（从 .xprplugin / 插件安装器导入到插件库，再安装到目标客户端 / 服务端）：";
            libLabel.Location = new Point(16, 342);
            libLabel.AutoSize = true;
            Controls.Add(libLabel);

            m_libList = new ListView();
            m_libList.Location = new Point(16, 362);
            m_libList.Size = new Size(726, 120);
            m_libList.View = View.Details;
            m_libList.FullRowSelect = true;
            m_libList.MultiSelect = false;
            m_libList.GridLines = false;
            m_libList.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            m_libList.Columns.Add("插件", 200);
            m_libList.Columns.Add("版本", 90);
            m_libList.Columns.Add("类型", 80);
            m_libList.Columns.Add("插件 ID", 220);
            m_libList.Columns.Add("插件库目录", 120);
            m_libList.SelectedIndexChanged += delegate { UpdateLibButtons(); };
            Controls.Add(m_libList);

            m_importPkgBtn = new Button();
            m_importPkgBtn.Text = "导入插件包 / 安装器…";
            m_importPkgBtn.Location = new Point(16, 490);
            m_importPkgBtn.Width = 140;
            m_importPkgBtn.Click += OnImportThirdParty;
            Controls.Add(m_importPkgBtn);

            m_importZipxBtn = new Button();
            m_importZipxBtn.Text = "导入 .zipx 集合…";
            m_importZipxBtn.Location = new Point(162, 490);
            m_importZipxBtn.Width = 140;
            m_importZipxBtn.Click += OnImportZipx;
            Controls.Add(m_importZipxBtn);

            m_exportZipxBtn = new Button();
            m_exportZipxBtn.Text = "导出 .zipx 集合…";
            m_exportZipxBtn.Location = new Point(308, 490);
            m_exportZipxBtn.Width = 140;
            m_exportZipxBtn.Click += OnExportZipx;
            Controls.Add(m_exportZipxBtn);

            m_exitBtn = new Button();
            m_exitBtn.Text = "退出";
            m_exitBtn.Location = new Point(658, 490);
            m_exitBtn.Width = 84;
            m_exitBtn.Click += delegate { Close(); };
            Controls.Add(m_exitBtn);

            m_toClientBtn = new Button();
            m_toClientBtn.Text = "安装到客户端";
            m_toClientBtn.Location = new Point(16, 526);
            m_toClientBtn.Width = 110;
            m_toClientBtn.Click += OnInstallToClient;
            Controls.Add(m_toClientBtn);

            m_toServerBtn = new Button();
            m_toServerBtn.Text = "安装到服务端";
            m_toServerBtn.Location = new Point(132, 526);
            m_toServerBtn.Width = 110;
            m_toServerBtn.Click += OnInstallToServer;
            Controls.Add(m_toServerBtn);

            m_removeLibBtn = new Button();
            m_removeLibBtn.Text = "从库移除";
            m_removeLibBtn.Location = new Point(248, 526);
            m_removeLibBtn.Width = 96;
            m_removeLibBtn.Click += OnRemoveFromLibrary;
            Controls.Add(m_removeLibBtn);

            m_sourceBtn = new Button();
            m_sourceBtn.Text = "插件源…";
            m_sourceBtn.Location = new Point(350, 526);
            m_sourceBtn.Width = 80;
            m_sourceBtn.Click += OnSetSource;
            Controls.Add(m_sourceBtn);

            m_checkBtn = new Button();
            m_checkBtn.Text = "检查更新";
            m_checkBtn.Location = new Point(436, 526);
            m_checkBtn.Width = 86;
            m_checkBtn.Click += OnCheckUpdates;
            Controls.Add(m_checkBtn);

            m_updateBtn = new Button();
            m_updateBtn.Text = "更新选中";
            m_updateBtn.Location = new Point(528, 526);
            m_updateBtn.Width = 86;
            m_updateBtn.Click += OnUpdateSelected;
            Controls.Add(m_updateBtn);

            m_rollbackBtn = new Button();
            m_rollbackBtn.Text = "回滚选中";
            m_rollbackBtn.Location = new Point(620, 526);
            m_rollbackBtn.Width = 86;
            m_rollbackBtn.Click += OnRollbackSelected;
            Controls.Add(m_rollbackBtn);

            Load += OnLoad;
        }

        private void OnLoad(object sender, EventArgs e)
        {
            LoadPlugins();
            string auto = AppLocator.Locate();
            if (!string.IsNullOrEmpty(auto))
            {
                m_dirBox.Text = auto;
            }
            RefreshDirStatus();
            RefreshList();
            RefreshLibrary();
        }

        private byte[] ReadResource(string name)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream s = asm.GetManifestResourceStream(name))
            {
                if (s == null) throw new Exception("缺少内嵌资源：" + name);
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }

        private void LoadPlugins()
        {
            m_pkgInfo.Clear();
            m_pkgBytes.Clear();
            foreach (PluginDef def in Catalog.Plugins)
            {
                try
                {
                    byte[] bytes = ReadResource(def.Resource);
                    PackageInfo info = XprPackage.ReadInfo(bytes);
                    m_pkgBytes[def.Id] = bytes;
                    m_pkgInfo[def.Id] = info;
                }
                catch (Exception ex)
                {
                    m_pkgInfo[def.Id] = null;
                    m_pkgBytes[def.Id] = null;
                    m_hint.Text = "内置插件 " + def.DisplayName + " 读取失败：" + ex.Message;
                }
            }
        }

        private string CurrentDir()
        {
            return m_dirBox.Text.Trim().Trim('"');
        }

        private bool CheckedDir()
        {
            string dir = CurrentDir();
            if (!AppLocator.IsValidAppDir(dir))
            {
                MessageBox.Show(this, "安装目录不对：目录里没有 tychat.exe。\r\n\r\n请点「自动搜索」或「浏览…」重新选择。",
                    "找不到 TYChat", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            return true;
        }

        private void RefreshDirStatus()
        {
            string dir = CurrentDir();
            if (dir.Length == 0)
            {
                m_dirStatus.Text = "尚未选择安装目录";
                m_dirStatus.ForeColor = Color.Gray;
            }
            else if (AppLocator.IsValidAppDir(dir))
            {
                m_dirStatus.Text = "✓ 已找到 TYChat（" + dir + "）";
                m_dirStatus.ForeColor = Color.FromArgb(0x1a, 0x7f, 0x37);
            }
            else
            {
                m_dirStatus.Text = "✗ 该目录下没有 tychat.exe";
                m_dirStatus.ForeColor = Color.FromArgb(0xc0, 0x39, 0x2b);
            }
            RefreshList();
        }

        private bool IsInstalled(string id)
        {
            string dir = CurrentDir();
            if (!AppLocator.IsValidAppDir(dir)) return false;
            return File.Exists(Path.Combine(Path.Combine(Path.Combine(dir, "ExPlugin"), id), "plugin.json"));
        }

        private void RefreshList()
        {
            m_list.BeginUpdate();
            m_list.Items.Clear();
            foreach (PluginDef def in Catalog.Plugins)
            {
                PackageInfo info = m_pkgInfo.ContainsKey(def.Id) ? m_pkgInfo[def.Id] : null;
                ListViewItem item = new ListViewItem(def.DisplayName);
                item.SubItems.Add(info != null ? info.Version : "—");
                item.SubItems.Add(IsInstalled(def.Id) ? "已安装" : "未安装");
                item.SubItems.Add(def.Description);
                item.Tag = def.Id;
                item.Checked = true;
                m_list.Items.Add(item);
            }
            m_list.EndUpdate();
        }

        private void OnAutoSearch(object sender, EventArgs e)
        {
            string dir = AppLocator.Locate();
            if (dir == null)
            {
                MessageBox.Show(this,
                    "没找到 TYChat 的安装目录。\r\n\r\n" +
                    "请点「浏览…」手动选择装了 TYChat 的文件夹（里面应有 tychat.exe）。",
                    "自动搜索", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            m_dirBox.Text = dir;
            m_hint.Text = "已自动找到安装目录。";
        }

        private void OnBrowse(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择 TYChat 的安装目录（里面应有 tychat.exe）";
                dlg.ShowNewFolderButton = false;
                string dir = CurrentDir();
                if (dir.Length > 0 && Directory.Exists(dir)) dlg.SelectedPath = dir;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    m_dirBox.Text = dlg.SelectedPath.TrimEnd('\\');
                    m_hint.Text = "已选择目录，请确认状态为「✓」。";
                }
            }
        }

        private void OnImport(object sender, EventArgs e)
        {
            if (!CheckedDir()) return;

            List<PluginDef> selected = new List<PluginDef>();
            foreach (ListViewItem item in m_list.Items)
            {
                if (!item.Checked) continue;
                string id = (string)item.Tag;
                foreach (PluginDef def in Catalog.Plugins)
                {
                    if (def.Id == id) { selected.Add(def); break; }
                }
            }
            if (selected.Count == 0)
            {
                MessageBox.Show(this, "请先勾选要导入的插件。", "没有选中插件",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // 已安装的提示覆盖
            bool hasInstalled = false;
            foreach (PluginDef def in selected) if (IsInstalled(def.Id)) hasInstalled = true;
            if (hasInstalled)
            {
                DialogResult r = MessageBox.Show(this,
                    "选中的插件里有已经安装过的。\r\n\r\n继续导入会覆盖旧文件（配置和运行数据 settings\\ 不受影响）。要覆盖吗？",
                    "覆盖已安装插件", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }

            string baseDir = Path.Combine(CurrentDir(), "ExPlugin");
            int ok = 0;
            StringBuilder failed = new StringBuilder();

            Cursor = Cursors.WaitCursor;
            try
            {
                foreach (PluginDef def in selected)
                {
                    try
                    {
                        byte[] bytes = m_pkgBytes.ContainsKey(def.Id) ? m_pkgBytes[def.Id] : null;
                        if (bytes == null) throw new Exception("内置包缺失或损坏");
                        XprPackage.Install(bytes, baseDir, true);
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        failed.AppendLine(def.DisplayName + "：" + ex.Message);
                    }
                }
            }
            finally
            {
                Cursor = Cursors.Default;
            }

            RefreshList();

            if (failed.Length > 0)
            {
                MessageBox.Show(this, "导入完成：" + ok + " 个成功，失败：" + "\r\n\r\n" + failed.ToString(),
                    "导入结果", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else
            {
                MessageBox.Show(this, "已导入 " + ok + " 个官方插件。\r\n\r\n重启 TYChat 后生效。",
                    "导入完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            m_hint.Text = "已导入 " + ok + " 个插件。";
        }

        // ---- 第三方插件 ----

        private void RefreshLibrary()
        {
            m_libList.BeginUpdate();
            m_libList.Items.Clear();
            List<LibPlugin> list = PluginLibrary.List();
            foreach (LibPlugin p in list)
            {
                ListViewItem item = new ListViewItem(p.Name);
                item.SubItems.Add(p.Version.Length > 0 ? p.Version : "—");
                item.SubItems.Add(p.Kind == "server" ? "服务端" : "客户端");
                item.SubItems.Add(p.Id);
                item.SubItems.Add("PluginLibrary\\" + p.Id);
                item.Tag = p;
                m_libList.Items.Add(item);
            }
            m_libList.EndUpdate();
            UpdateLibButtons();
        }

        private LibPlugin CurrentLib()
        {
            if (m_libList.SelectedItems.Count == 0) return null;
            return m_libList.SelectedItems[0].Tag as LibPlugin;
        }

        private void UpdateLibButtons()
        {
            LibPlugin p = CurrentLib();
            m_toClientBtn.Enabled = p != null && p.Kind != "server";
            m_toServerBtn.Enabled = p != null && p.Kind == "server";
            m_removeLibBtn.Enabled = p != null;
            m_updateBtn.Enabled = p != null;
            m_rollbackBtn.Enabled = p != null;
        }

        // ---- 插件源 / 检查更新 / 更新 / 回滚（§3.5，图形入口） ----

        private string SourceFile() { return Path.Combine(PluginLibrary.RootDir(), ".source.txt"); }

        private string LoadSource()
        {
            try { if (File.Exists(SourceFile())) return File.ReadAllText(SourceFile(), Encoding.UTF8).Trim(); } catch { }
            return "";
        }

        private void OnSetSource(object sender, EventArgs e)
        {
            using (Form dlg = new Form())
            {
                dlg.Text = "插件源";
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.MinimizeBox = false;
                dlg.MaximizeBox = false;
                dlg.ClientSize = new Size(540, 130);
                Label lbl = new Label();
                lbl.Text = "插件源：本地目录或 http(s) 基地址（目录内需有 index.json）";
                lbl.Location = new Point(12, 12);
                lbl.AutoSize = true;
                dlg.Controls.Add(lbl);
                TextBox box = new TextBox();
                box.Location = new Point(12, 40);
                box.Width = 516;
                box.Text = LoadSource();
                dlg.Controls.Add(box);
                Button ok = new Button();
                ok.Text = "保存";
                ok.Location = new Point(356, 86);
                ok.DialogResult = DialogResult.OK;
                dlg.Controls.Add(ok);
                Button cancel = new Button();
                cancel.Text = "取消";
                cancel.Location = new Point(440, 86);
                cancel.DialogResult = DialogResult.Cancel;
                dlg.Controls.Add(cancel);
                dlg.AcceptButton = ok;
                dlg.CancelButton = cancel;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    Directory.CreateDirectory(PluginLibrary.RootDir());
                    File.WriteAllText(SourceFile(), box.Text.Trim(), new UTF8Encoding(false));
                    m_hint.Text = "已保存插件源：" + box.Text.Trim();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "保存插件源失败：\r\n" + ex.Message, "插件源",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void OnCheckUpdates(object sender, EventArgs e)
        {
            string source = LoadSource();
            if (source.Length == 0)
            {
                MessageBox.Show(this, "请先点「插件源…」设置插件源（含 index.json 的目录或 http 基地址）。",
                    "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try
            {
                string text = string.Join("\r\n", Program.SourceCheck(source).ToArray());
                MessageBox.Show(this, text, "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "检查更新失败：\r\n" + ex.Message, "检查更新",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OnUpdateSelected(object sender, EventArgs e)
        {
            LibPlugin p = CurrentLib();
            if (p == null) return;
            string source = LoadSource();
            if (source.Length == 0)
            {
                MessageBox.Show(this, "请先点「插件源…」设置插件源。", "更新插件",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try
            {
                PackageInfo info = Program.SourceUpdate(p.Id, source);
                RefreshLibrary();
                MessageBox.Show(this, "已更新 " + info.Id + " → " + info.Version +
                    "\r\n旧版本已备份到 .backups，可用「回滚选中」还原。", "更新插件",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "更新失败：\r\n" + ex.Message, "更新插件",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OnRollbackSelected(object sender, EventArgs e)
        {
            LibPlugin p = CurrentLib();
            if (p == null) return;
            try
            {
                PackageInfo info = PluginLibrary.Rollback(p.Id);
                RefreshLibrary();
                MessageBox.Show(this, "已回滚 " + info.Id + " → " + info.Version, "回滚",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "回滚失败：\r\n" + ex.Message, "回滚",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OnImportThirdParty(object sender, EventArgs e)
        {
            string file;
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "选择插件包（.xprplugin / .zipx）或插件安装器（.exe）";
                dlg.Filter = "插件包或插件安装器 (*.xprplugin;*.zipx;*.exe)|*.xprplugin;*.zipx;*.exe|所有文件 (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                file = dlg.FileName;
            }

            byte[] head;
            try { head = PluginImporter.ReadHead(file, 8); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "读取文件失败：\r\n" + ex.Message, "导入失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (XprPackage.HasZipMagic(head))
            {
                ImportZipxFile(file, true);
                return;
            }

            List<EmbeddedPackage> pkgs = new List<EmbeddedPackage>();
            List<string> errors = new List<string>();
            try
            {
                if (XprPackage.HasXprMagic(head))
                {
                    byte[] bytes = File.ReadAllBytes(file);
                    PackageInfo info = XprPackage.ReadInfo(bytes);
                    pkgs.Add(new EmbeddedPackage { Source = Path.GetFileName(file), Bytes = bytes, Info = info });
                }
                else if (head.Length >= 2 && head[0] == 'M' && head[1] == 'Z')
                {
                    pkgs = InstallerReader.Read(file, out errors);
                }
                else
                {
                    errors.Add("不是受支持的插件包或插件安装器（需要 .xprplugin、.zipx 或插件安装器 .exe）");
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }

            if (errors.Count > 0 || pkgs.Count == 0)
            {
                if (errors.Count == 0) errors.Add("没有找到可导入的插件包");
                MessageBox.Show(this, "导入失败：\r\n\r\n" + string.Join("\r\n", errors.ToArray()), "导入失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            ImportPackagesToLibrary(pkgs);
        }

        private void ImportPackagesToLibrary(List<EmbeddedPackage> pkgs)
        {
            List<string> errors = new List<string>();
            List<string> imported = new List<string>();
            HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool exists = false;
            foreach (EmbeddedPackage p in pkgs)
            {
                if (!ids.Add(p.Info.Id))
                    errors.Add("安装器里出现重复插件 id：" + p.Info.Id);
                if (Directory.Exists(Path.Combine(PluginLibrary.RootDir(), p.Info.Id)))
                    exists = true;
            }
            if (errors.Count > 0)
            {
                MessageBox.Show(this, "导入失败：\r\n\r\n" + string.Join("\r\n", errors.ToArray()), "导入失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (exists)
            {
                DialogResult r = MessageBox.Show(this,
                    "插件库里已有同名插件。\r\n\r\n覆盖导入吗？（旧版本会备份到插件库的 .backups）",
                    "已存在", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }

            foreach (EmbeddedPackage p in pkgs)
            {
                try
                {
                    PluginLibrary.Import(p.Bytes, true);
                    imported.Add(p.Info.Id + " " + p.Info.Version);
                }
                catch (Exception ex)
                {
                    errors.Add(p.Info.Id + "：" + ex.Message);
                }
            }
            RefreshLibrary();
            int total = imported.Count;
            if (errors.Count > 0)
            {
                MessageBox.Show(this,
                    "已导入 " + total + " 个插件，失败 " + errors.Count + " 个：\r\n\r\n" +
                    string.Join("\r\n", errors.ToArray()),
                    "导入安装器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else
            {
                MessageBox.Show(this,
                    "已导入 " + total + " 个插件到插件库：" + string.Join("、", imported.ToArray()) +
                    "\r\n\r\n在列表里选中后点「安装到客户端」或「安装到服务端」即可。",
                    "导入完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            m_hint.Text = "已导入 " + total + " 个插件到插件库" + (errors.Count > 0 ? "（" + errors.Count + " 个失败）" : "");
        }

        private void OnInstallToClient(object sender, EventArgs e)
        {
            InstallToTarget(false);
        }

        private void OnInstallToServer(object sender, EventArgs e)
        {
            InstallToTarget(true);
        }

        private void InstallToTarget(bool toServer)
        {
            LibPlugin p = CurrentLib();
            if (p == null)
            {
                MessageBox.Show(this, "先在第三方插件列表里选中一个插件。", "未选择",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (toServer && p.Kind != "server")
            {
                MessageBox.Show(this, "「" + p.Name + "」是客户端插件，请点「安装到客户端」。", "目标不匹配",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!toServer && p.Kind == "server")
            {
                MessageBox.Show(this, "「" + p.Name + "」是服务端插件，请点「安装到服务端」。", "目标不匹配",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!CheckedDir()) return;

            string dir = CurrentDir();
            string exDir = Path.Combine(dir, "ExPlugin");
            string hubDir = Path.Combine(exDir, "hub");
            string targetBase = toServer ? Path.Combine(hubDir, "ServerExPlugin") : exDir;

            if (toServer && !Directory.Exists(hubDir))
            {
                MessageBox.Show(this,
                    "没有找到 Hub 插件目录：\r\n" + hubDir + "\r\n\r\n请先导入「TYChat 服务端」官方插件。",
                    "需要先安装服务端", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string dst = Path.Combine(targetBase, p.Id);
            if (Directory.Exists(dst))
            {
                DialogResult r = MessageBox.Show(this,
                    "目标目录已有 " + p.Id + "：\r\n" + dst + "\r\n\r\n覆盖安装吗？",
                    "已存在", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }

            try { PluginLibrary.InstallFromLibrary(p.Id, targetBase, PluginLibrary.RootDir()); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "安装失败：\r\n" + ex.Message, "安装失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            RefreshList();
            MessageBox.Show(this,
                "已把「" + p.Name + "」安装到" + (toServer ? "服务端" : "客户端") + "：\r\n" + dst +
                "\r\n\r\n重启 TYChat 后生效。",
                "安装完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            m_hint.Text = "已安装 " + p.Id + "（" + (toServer ? "服务端" : "客户端") + "）";
        }

        private void OnRemoveFromLibrary(object sender, EventArgs e)
        {
            LibPlugin p = CurrentLib();
            if (p == null) return;
            DialogResult r = MessageBox.Show(this,
                "从插件库删除「" + p.Name + "」（" + p.Id + "）吗？\r\n\r\n不会影响已经安装到 TYChat 的那份。",
                "从库移除", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;

            try { PluginLibrary.Remove(p.Id); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "删除失败：\r\n" + ex.Message, "移除失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            RefreshLibrary();
            m_hint.Text = "已从插件库移除 " + p.Id;
        }

        // ---- .zipx 插件集合 ----

        private void OnImportZipx(object sender, EventArgs e)
        {
            string file;
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "选择 .zipx 插件集合";
                dlg.Filter = "TYChat 插件集合 (*.zipx)|*.zipx|所有文件 (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                file = dlg.FileName;
            }
            ImportZipxFile(file, true);
        }

        private int ImportZipxFile(string file, bool showResult)
        {
            int ok = 0;
            List<string> errors = new List<string>();
            try
            {
                ok = PluginLibrary.ImportZipx(file, errors);
            }
            catch (Exception ex)
            {
                if (showResult)
                {
                    MessageBox.Show(this, "读取集合失败：\r\n" + ex.Message, "导入 .zipx 失败",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return -1;
            }

            RefreshLibrary();

            if (showResult)
            {
                if (errors.Count > 0)
                {
                    MessageBox.Show(this,
                        "已从集合导入 " + ok + " 个插件，失败 " + errors.Count + " 个：\r\n\r\n" +
                        string.Join("\r\n", errors.ToArray()),
                        "导入 .zipx", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                else
                {
                    MessageBox.Show(this,
                        "已从集合导入 " + ok + " 个插件到插件库。\r\n\r\n" +
                        "在列表里选中后点「安装到客户端」或「安装到服务端」即可。",
                        "导入 .zipx", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            m_hint.Text = "已从 .zipx 集合导入 " + ok + " 个插件到插件库";
            return ok;
        }

        private void OnExportZipx(object sender, EventArgs e)
        {
            string file;
            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.Title = "导出 .zipx 插件集合（包含插件库里的全部插件）";
                dlg.Filter = "TYChat 插件集合 (*.zipx)|*.zipx";
                dlg.FileName = "MyPlugins.zipx";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                file = dlg.FileName;
            }
            ExportZipxFile(file, true);
        }

        private int ExportZipxFile(string file, bool showResult)
        {
            try
            {
                int n = PluginLibrary.ExportZipx(file);
                if (showResult)
                {
                    MessageBox.Show(this,
                        "已导出 " + n + " 个插件包到：\r\n" + file + "\r\n\r\n" +
                        "把 .zipx 发给别人，在安装管理器里「导入 .zipx 集合…」即可一键导入。",
                        "导出 .zipx", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                m_hint.Text = "已导出 .zipx 集合：" + file;
                return n;
            }
            catch (Exception ex)
            {
                if (showResult)
                {
                    MessageBox.Show(this, "导出失败：\r\n" + ex.Message, "导出 .zipx 失败",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return -1;
            }
        }
    }

    // =======================================================================
    // 入口
    // =======================================================================

    internal static class Program
    {
        private sealed class CliOptions
        {
            public bool Silent;
            public bool Uninstall;
            public bool Help;
            public string Dir = "";
            public string ImportFile = "";
            public string InstallId = "";
            public string Target = "client";
            public string ZipxFile = "";
            public string ExportFile = "";
            public string VerifyFile = "";
            public string ProbeFile = "";
            public string Source = "";
            public bool Check;
            public string UpdateId = "";
            public string RollbackId = "";
        }

        private const string HelpText =
            "TYChat 官方插件安装管理器 —— 参数说明\r\n" +
            "\r\n" +
            "不带任何参数时打开图形界面。\r\n" +
            "\r\n" +
            "静默参数（可组合；/ 与 -- 前缀等价，大小写不敏感）：\r\n" +
            "  /S, --silent              不显示窗口、不弹任何提示\r\n" +
            "  /DIR=<目录>               指定 TYChat 安装目录；不给则自动搜索\r\n" +
            "  /import=<文件>            导入插件包（.xprplugin / .zipx）或插件安装器 (.exe) 到插件库（不自动安装）\r\n" +
            "  /install=<插件id>         从插件库安装指定插件；配合 /target=\r\n" +
            "  /target=client|server     安装目标：客户端（默认）或服务端\r\n" +
            "  /zipx=<文件.zipx>         导入 .zipx 插件集合到插件库（集合内全部插件）\r\n" +
            "  /export=<文件.zipx>       把插件库导出为 .zipx 插件集合\r\n" +
            "  /uninstall                删除可卸载的官方插件（保留 ExPluginManager）\r\n" +
            "  /verify=<文件>            验证 .xprplugin 的发布者签名（有效退出 0；无效或未签名退出 1）\r\n" +
            "  /probe=<文件>             只读识别插件安装器（.exe）内嵌的插件包（不导入、不修改任何文件；结果写 officialplugins-result.txt）\r\n" +
            "  /source=<目录|URL>        插件源：目录或 http(s) 基地址（内有 index.json：{\"plugins\":[{\"id\",\"version\",\"file\"}]}）\r\n" +
            "  /check                    配合 /source：列出可更新插件（结果写入程序目录 officialplugins-result.txt）\r\n" +
            "  /update=<插件id>          配合 /source：从源更新到最新版（必须签名有效且发布者一致；旧版自动备份）\r\n" +
            "  /rollback=<插件id>        回滚到插件库 .backups 里的上一版原始包\r\n" +
            "  /help, /?, -h, --help     显示本说明\r\n" +
            "\r\n" +
            "示例：\r\n" +
            "  打开图形界面：\r\n" +
            "    TYChat-OfficialPlugins-Setup.exe\r\n" +
            "  自动找安装目录并静默导入全部官方插件：\r\n" +
            "    TYChat-OfficialPlugins-Setup.exe /S\r\n" +
            "  指定目录导入全部官方插件：\r\n" +
            "    TYChat-OfficialPlugins-Setup.exe /S /DIR=\"C:\\Program Files\\TYChat\"\r\n" +
            "  只把一个 .xprplugin 导入到插件库：\r\n" +
            "    TYChat-OfficialPlugins-Setup.exe /S /import=\"D:\\pkgs\\MyPlugin.xprplugin\"\r\n" +
            "  从插件库安装到客户端：\r\n" +
            "    TYChat-OfficialPlugins-Setup.exe /S /install=MyPlugin /target=client /DIR=\"...\"\r\n" +
            "  从插件库安装到服务端（需先装 Hub）：\r\n" +
            "    TYChat-OfficialPlugins-Setup.exe /S /install=FileTransferServerTool /target=server /DIR=\"...\"\r\n" +
            "  导入 .zipx 集合并安装其中一个插件：\r\n" +
            "    TYChat-OfficialPlugins-Setup.exe /S /zipx=\"D:\\pkgs\\All.zipx\" /install=MyPlugin /target=client /DIR=\"...\"\r\n" +
            "  把插件库导出为 .zipx：\r\n" +
            "    TYChat-OfficialPlugins-Setup.exe /S /export=\"D:\\pkgs\\All.zipx\"\r\n" +
            "  删除可卸载的官方插件：\r\n" +
            "    TYChat-OfficialPlugins-Setup.exe /S /uninstall /DIR=\"...\"\r\n" +
            "\r\n" +
            "说明：\r\n" +
            "  - 插件库位置：<本程序所在目录>\\PluginLibrary\\\r\n" +
            "  - 官方插件：hub（服务端）、ExPluginManager（插件管理，随客户端自带）\r\n" +
            "  - 插件安装器（.exe）：.NET 程序集；.NET（Core）安装器（.NET 8 / 10）的 apphost + 同目录伴生 *Setup.dll，或单文件 bundle 内嵌托管 PE；只读内嵌的 .xprplugin 或可转换的旧式 zip 载荷，不运行该 exe\r\n" +
            "  - 覆盖安装前请先退出 TYChat / 停止 Hub；运行中会拒绝覆盖\r\n" +
            "  - 客户端插件装到 <安装目录>\\ExPlugin\\<id>\\；\r\n" +
            "    服务端插件装到 <安装目录>\\ExPlugin\\hub\\ServerExPlugin\\<id>\\\r\n" +
            "  - 失败信息写入本程序目录的 officialplugins-setup-error.log\r\n" +
            "\r\n" +
            "退出码：0 = 成功；1 = 失败";

        private static CliOptions ParseArgs(string[] args)
        {
            CliOptions o = new CliOptions();
            foreach (string raw in args)
            {
                string a = raw.Trim();
                if (a.Length == 0) continue;

                string key = a;
                string val = "";
                int eq = a.IndexOf('=');
                if (eq >= 0)
                {
                    key = a.Substring(0, eq);
                    val = a.Substring(eq + 1).Trim('"');
                }

                string k = key.TrimStart('-', '/').ToLowerInvariant();

                if (k == "s" || k == "silent") { o.Silent = true; continue; }
                if (k == "elevated") { continue; } // 内部参数：已通过 UAC 以管理员重启
                if (k == "uninstall") { o.Uninstall = true; continue; }
                if (k == "help" || k == "h" || k == "?") { o.Help = true; continue; }

                if (k == "dir")
                {
                    if (val.Length == 0) throw new ArgumentException("/DIR= 需要一个目录路径：/DIR=<目录>");
                    o.Dir = val;
                    continue;
                }
                if (k == "verify") { if (val.Length == 0) throw new ArgumentException("/verify= 需要一个 .xprplugin 文件：/verify=<文件>"); o.VerifyFile = val; continue; }
                if (k == "probe") { if (val.Length == 0) throw new ArgumentException("/probe= 需要一个插件安装器 (.exe) 文件：/probe=<文件>"); o.ProbeFile = val; continue; }
                if (k == "source") { if (val.Length == 0) throw new ArgumentException("/source= 需要一个目录或 URL：/source=<目录|URL>"); o.Source = val; continue; }
                if (k == "check") { o.Check = true; continue; }
                if (k == "update") { if (val.Length == 0) throw new ArgumentException("/update= 需要一个插件 id：/update=<插件id>"); o.UpdateId = val; continue; }
                if (k == "rollback") { if (val.Length == 0) throw new ArgumentException("/rollback= 需要一个插件 id：/rollback=<插件id>"); o.RollbackId = val; continue; }

                if (k == "import")
                {
                    if (val.Length == 0) throw new ArgumentException("/import= 需要一个插件包（.xprplugin / .zipx）或插件安装器 (.exe) 文件：/import=<文件>");
                    o.ImportFile = val;
                    continue;
                }
                if (k == "install")
                {
                    if (val.Length == 0) throw new ArgumentException("/install= 需要一个插件 id：/install=<插件id>");
                    o.InstallId = val;
                    continue;
                }
                if (k == "target")
                {
                    string t = val.ToLowerInvariant();
                    if (t != "client" && t != "server")
                        throw new ArgumentException("/target 只能是 client 或 server，收到：" + val);
                    o.Target = t;
                    continue;
                }
                if (k == "zipx")
                {
                    if (val.Length == 0) throw new ArgumentException("/zipx= 需要一个 .zipx 文件：/zipx=<文件.zipx>");
                    o.ZipxFile = val;
                    continue;
                }
                if (k == "export")
                {
                    if (val.Length == 0) throw new ArgumentException("/export= 需要一个 .zipx 文件：/export=<文件.zipx>");
                    o.ExportFile = val;
                    continue;
                }

                throw new ArgumentException("未知参数：" + raw);
            }
            return o;
        }

        private static void ShowHelp()
        {
            MessageBox.Show(HelpText, "TYChat 官方插件安装管理器 - 参数说明",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        [STAThread]
        private static void Main(string[] args)
        {
            bool silentFlag = false;
            foreach (string a in args)
            {
                string k = a.Trim().TrimStart('-', '/').ToLowerInvariant();
                if (k == "s" || k == "silent") silentFlag = true;
            }

            bool quiet = silentFlag;
            try
            {
                CliOptions o = ParseArgs(args);

                if (o.Help)
                {
                    ShowHelp();
                    return;
                }

                // /probe：只读识别插件安装器（不导入、不提权、不改任何文件）
                if (o.ProbeFile.Length > 0)
                {
                    RunProbe(o.ProbeFile);
                    return;
                }

                quiet = o.Silent || o.ImportFile.Length > 0 || o.InstallId.Length > 0 ||
                        o.ZipxFile.Length > 0 || o.ExportFile.Length > 0 ||
                        o.VerifyFile.Length > 0 || o.Check || o.UpdateId.Length > 0 || o.RollbackId.Length > 0;

                // app.manifest 是 asInvoker：只有要写入的目标（插件库 / 安装目录 / TYChat 目录）在系统位置时才触发 UAC。
                // /verify 与 /check 只读，不触发提权。
                bool writes = o.ImportFile.Length > 0 || o.InstallId.Length > 0 || o.ZipxFile.Length > 0 ||
                              o.ExportFile.Length > 0 || o.Uninstall || o.UpdateId.Length > 0 ||
                              o.RollbackId.Length > 0 || !quiet;
                bool needAdmin = false;
                if (writes)
                {
                    needAdmin = TYChatElevation.Elevation.PathNeedsAdmin(PluginLibrary.RootDir());
                    if (o.Dir.Length > 0) needAdmin |= TYChatElevation.Elevation.PathNeedsAdmin(o.Dir);
                    if (o.InstallId.Length > 0 || o.Uninstall || !quiet)
                    {
                        try
                        {
                            string loc = AppLocator.IsValidAppDir(o.Dir) ? o.Dir : AppLocator.Locate();
                            if (loc != null) needAdmin |= TYChatElevation.Elevation.PathNeedsAdmin(loc);
                        }
                        catch { }
                    }
                }
                if (TYChatElevation.Elevation.EnsureElevatedIfNeeded(needAdmin, args)) return;

                if (quiet)
                {
                    RunSilent(o.Dir, o.Uninstall, o.ImportFile, o.InstallId, o.Target, o.ZipxFile, o.ExportFile,
                              o.VerifyFile, o.Source, o.Check, o.UpdateId, o.RollbackId);
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
            catch (Exception ex)
            {
                LogError(ex);
                if (!quiet)
                {
                    MessageBox.Show("操作失败：\r\n\r\n" + ex.Message +
                        "\r\n\r\n运行 /help 可查看全部参数说明。", "TYChat 官方插件安装管理器",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                Environment.Exit(1);
            }
        }

        private static void RunProbe(string path)
        {
            var sb = new System.Text.StringBuilder();
            List<string> errs;
            List<EmbeddedPackage> pkgs;
            try
            {
                pkgs = InstallerReader.Read(path, out errs);
            }
            catch (Exception ex)
            {
                WriteResult("probe 失败：" + ex.Message + "\r\n");
                Environment.Exit(1);
                return;
            }
            sb.Append("识别到 ").Append(pkgs.Count).Append(" 个插件：\r\n");
            foreach (EmbeddedPackage p in pkgs)
                sb.Append("  ").Append(p.Info.Id).Append(' ').Append(p.Info.Version).Append("（来源 ").Append(p.Source).Append("）\r\n");
            foreach (string e in errs) sb.Append("  错误：").Append(e).Append("\r\n");
            WriteResult(sb.ToString());
            Environment.Exit(pkgs.Count > 0 && errs.Count == 0 ? 0 : 1);
        }

        private static void WriteResult(string text)
        {
            try { Console.WriteLine(text); } catch { }
            try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "officialplugins-result.txt"), text, new UTF8Encoding(false)); } catch { }
        }

        private static void SplitSource(string source, out string indexLoc, out string baseLoc, out bool isUrl)
        {
            string s = source.Trim();
            isUrl = s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            if (isUrl)
            {
                if (s.EndsWith("/index.json", StringComparison.OrdinalIgnoreCase)) baseLoc = s.Substring(0, s.Length - "/index.json".Length);
                else baseLoc = s.TrimEnd('/');
                indexLoc = baseLoc + "/index.json";
            }
            else if (Directory.Exists(s))
            {
                baseLoc = Path.GetFullPath(s);
                indexLoc = Path.Combine(baseLoc, "index.json");
            }
            else
            {
                indexLoc = Path.GetFullPath(s);
                baseLoc = Path.GetDirectoryName(indexLoc);
            }
        }

        private sealed class SourceEntry
        {
            public string Id = "";
            public string Version = "";
            public string File = "";
        }

        private static List<SourceEntry> ReadIndex(string source)
        {
            string indexLoc, baseLoc;
            bool isUrl;
            SplitSource(source, out indexLoc, out baseLoc, out isUrl);
            byte[] bytes;
            if (isUrl)
            {
                using (HttpClient c = new HttpClient())
                {
                    c.Timeout = TimeSpan.FromSeconds(30);
                    bytes = c.GetByteArrayAsync(indexLoc).GetAwaiter().GetResult();
                }
            }
            else bytes = File.ReadAllBytes(indexLoc);
            List<SourceEntry> list = new List<SourceEntry>();
            using (JsonDocument doc = JsonDocument.Parse(bytes))
            {
                JsonElement plugs;
                if (!doc.RootElement.TryGetProperty("plugins", out plugs) || plugs.ValueKind != JsonValueKind.Array)
                    throw new Exception("index.json 缺少 plugins 数组");
                foreach (JsonElement e in plugs.EnumerateArray())
                {
                    SourceEntry se = new SourceEntry();
                    JsonElement v;
                    if (e.TryGetProperty("id", out v) && v.ValueKind == JsonValueKind.String) se.Id = v.GetString();
                    if (e.TryGetProperty("version", out v) && v.ValueKind == JsonValueKind.String) se.Version = v.GetString();
                    if (e.TryGetProperty("file", out v) && v.ValueKind == JsonValueKind.String) se.File = v.GetString();
                    if (se.Id.Length > 0) list.Add(se);
                }
            }
            return list;
        }

        internal static List<string> SourceCheck(string source)
        {
            List<SourceEntry> srcs = ReadIndex(source);
            List<LibPlugin> lib = PluginLibrary.List();
            List<string> lines = new List<string>();
            foreach (SourceEntry e in srcs)
            {
                string local = "";
                foreach (LibPlugin p in lib) if (string.Equals(p.Id, e.Id, StringComparison.OrdinalIgnoreCase)) { local = p.Version; break; }
                bool upd = local.Length == 0 || !string.Equals(local, e.Version, StringComparison.OrdinalIgnoreCase);
                lines.Add((upd ? "可更新 " : "已是最新 ") + e.Id + " 本地=" + (local.Length == 0 ? "(未安装)" : local) + " 源=" + e.Version);
            }
            if (lines.Count == 0) lines.Add("源里没有插件");
            return lines;
        }

        internal static PackageInfo SourceUpdate(string id, string source)
        {
            List<SourceEntry> srcs = ReadIndex(source);
            SourceEntry pick = null;
            foreach (SourceEntry e in srcs) if (string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)) pick = e;
            if (pick == null) throw new Exception("源里没有插件：" + id);
            if (pick.File.Length == 0) throw new Exception("index.json 里 " + id + " 缺 file");
            string indexLoc, baseLoc;
            bool isUrl;
            SplitSource(source, out indexLoc, out baseLoc, out isUrl);
            byte[] pkg;
            if (isUrl)
            {
                using (HttpClient c = new HttpClient())
                {
                    c.Timeout = TimeSpan.FromSeconds(30);
                    pkg = c.GetByteArrayAsync(baseLoc.TrimEnd('/') + "/" + pick.File.TrimStart('/')).GetAwaiter().GetResult();
                }
            }
            else pkg = File.ReadAllBytes(Path.Combine(baseLoc, pick.File));
            SigInfo sig = XprPackage.VerifySignature(pkg);
            if (!sig.Signed) throw new Exception("内网源更新必须带有效签名（未签名包被拒绝）：" + pick.File);
            if (!sig.Valid) throw new Exception("签名无效（包可能被篡改）：" + sig.Reason);
            string oldKey = PluginLibrary.KeyIdOf(pick.Id);
            if (oldKey.Length > 0 && oldKey != sig.KeyId)
                throw new Exception("发布者不一致（本地 " + oldKey + "，源 " + sig.KeyId + "）：拒绝更新");
            PackageInfo local = null;
            try
            {
                string lp = PluginLibrary.PackagePath(pick.Id);
                if (File.Exists(lp)) local = XprPackage.ReadInfo(File.ReadAllBytes(lp));
            }
            catch { }
            if (local != null && string.Equals(local.Version, pick.Version, StringComparison.OrdinalIgnoreCase))
                throw new Exception("已是最新版本：" + pick.Id + " " + local.Version);
            return PluginLibrary.Import(pkg, true);
        }

        private static void RunSilent(string forcedDir, bool uninstall, string importFile,
                                      string installId, string target, string zipxFile, string exportFile,
                                      string verifyFile = "", string source = "", bool check = false,
                                      string updateId = "", string rollbackId = "")
        {
            if (verifyFile.Length > 0)
            {
                SigInfo s = XprPackage.VerifySignature(File.ReadAllBytes(verifyFile));
                if (!s.Signed) { WriteResult("未签名（无法验证发布者）：" + verifyFile); throw new Exception("未签名（无法验证发布者）"); }
                if (!s.Valid) { WriteResult("签名无效：" + s.Reason); throw new Exception("签名无效：" + s.Reason); }
                WriteResult("签名有效：Ed25519 发布者 " + s.KeyId);
                return;
            }
            if (check || updateId.Length > 0)
            {
                if (source.Length == 0) throw new Exception("/check 或 /update 需要 /source=<目录或 URL>");
                if (updateId.Length > 0)
                {
                    PackageInfo info = SourceUpdate(updateId, source);
                    WriteResult("已更新 " + info.Id + " -> " + info.Version);
                    return;
                }
                WriteResult(string.Join("\r\n", SourceCheck(source).ToArray()));
                return;
            }
            if (rollbackId.Length > 0)
            {
                PackageInfo info = PluginLibrary.Rollback(rollbackId);
                WriteResult("已回滚 " + info.Id + " -> " + info.Version);
                return;
            }
            if (source.Length > 0 && !check && updateId.Length == 0)
                throw new Exception("/source= 需要配合 /check 或 /update=<id> 使用");
            if (zipxFile.Length > 0)
            {
                List<string> errs = new List<string>();
                PluginLibrary.ImportZipx(zipxFile, errs);
                if (errs.Count > 0)
                    throw new Exception("导入 .zipx 时部分插件失败：" + string.Join("；", errs.ToArray()));
                // 只导入到插件库；要安装到客户端/服务端需再给 /install=<id>
                if (installId.Length == 0) return;
            }

            if (exportFile.Length > 0)
            {
                PluginLibrary.ExportZipx(exportFile);
                return;
            }

            if (importFile.Length > 0)
            {
                ImportOutcome outcome = PluginImporter.ImportFile(importFile);
                if (outcome.Errors.Count > 0)
                    throw new Exception("导入插件失败：" + string.Join("；", outcome.Errors.ToArray()));
                // 只导入到插件库；要安装到客户端/服务端必须显式给 /install=<id>
                if (installId.Length == 0) return;
            }

            if (installId.Length > 0)
            {
                string dir = AppLocator.IsValidAppDir(forcedDir) ? forcedDir : AppLocator.Locate();
                if (dir == null) throw new Exception("找不到 TYChat 安装目录（可用 /DIR=<路径> 指定）");

                string exDir = Path.Combine(dir, "ExPlugin");
                string hubDir = Path.Combine(exDir, "hub");
                string libRoot = PluginLibrary.RootDir();
                string src = Path.Combine(libRoot, installId);
                if (!Directory.Exists(src)) throw new Exception("插件库里没有 " + installId);

                bool isServer = File.Exists(Path.Combine(src, "server-plugin.json")) &&
                                !File.Exists(Path.Combine(src, "plugin.json"));
                bool toServer = target == "server";

                if (toServer && !isServer)
                    throw new Exception(installId + " 是客户端插件，不能安装到服务端（去掉 /target=server）");
                if (!toServer && isServer)
                    throw new Exception(installId + " 是服务端插件，请加 /target=server");
                if (toServer && !Directory.Exists(hubDir))
                    throw new Exception("没有找到 Hub 插件目录：" + hubDir + "，请先安装 TYChat 服务端");

                string targetBase = toServer ? Path.Combine(hubDir, "ServerExPlugin") : exDir;
                PluginLibrary.InstallFromLibrary(installId, targetBase, libRoot);
                return;
            }

            string dir2 = AppLocator.IsValidAppDir(forcedDir) ? forcedDir : AppLocator.Locate();
            if (dir2 == null) throw new Exception("找不到 TYChat 安装目录（可用 /DIR=<路径> 指定）");

            string baseDir = Path.Combine(dir2, "ExPlugin");
            Assembly asm = Assembly.GetExecutingAssembly();

            if (uninstall)
            {
                foreach (PluginDef def in Catalog.Plugins)
                {
                    if (def.Uninstallable) XprPackage.Uninstall(def.Id, baseDir);
                }
                return;
            }

            foreach (PluginDef def in Catalog.Plugins)
            {
                XprPackage.Install(ReadResource(asm, def.Resource), baseDir, true);
            }
        }

        private static byte[] ReadResource(Assembly asm, string name)
        {
            using (Stream s = asm.GetManifestResourceStream(name))
            {
                if (s == null) throw new Exception("缺少内嵌资源：" + name);
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }

        private static void LogError(Exception ex)
        {
            try
            {
                string dir = AppContext.BaseDirectory;
                File.WriteAllText(Path.Combine(dir, "officialplugins-setup-error.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" + ex.ToString());
            }
            catch { }
        }
    }
}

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
using System.Security.Cryptography;
using System.Text;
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
        public int FileCount;
        public long PayloadSize;
    }

    internal static class XprPackage
    {
        private const int HeaderSize = 384;
        private const int OffFormatVersion = 8;
        private const int OffHeaderSize = 12;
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

        private static bool IsSafePath(string p)
        {
            if (string.IsNullOrEmpty(p) || p.Length > 1024) return false;
            if (p.StartsWith("/") || p.Contains("\\") || p.Contains(":")) return false;
            foreach (string seg in p.Split('/'))
            {
                if (seg.Length == 0 || seg == "." || seg == "..") return false;
            }
            return true;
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
            if (payloadSize64 > (ulong)(pkg.Length - HeaderSize)) throw new Exception("payload 越界");
            int payloadSize = (int)payloadSize64;

            byte[] payloadSha = new byte[32];
            Array.Copy(pkg, OffPayloadSha, payloadSha, 0, 32);
            byte[] payload = new byte[payloadSize];
            Array.Copy(pkg, HeaderSize, payload, 0, payloadSize);
            if (!SameBytes(Sha256(payload), 0, payloadSha, 0, 32))
                throw new Exception("payload SHA-256 不匹配（文件已损坏或被篡改）");

            // zlib：2 字节头 + raw deflate + 4 字节 adler32
            byte[] archive;
            try
            {
                using (MemoryStream ms = new MemoryStream(payload, 2, payload.Length - 6))
                using (DeflateStream ds = new DeflateStream(ms, CompressionMode.Decompress))
                using (MemoryStream outMs = new MemoryStream((int)archiveSize))
                {
                    byte[] buf = new byte[65536];
                    int n;
                    while ((n = ds.Read(buf, 0, buf.Length)) > 0) outMs.Write(buf, 0, n);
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

            int count = (int)U32(archive, 8);
            int fileCount = (int)U32(pkg, OffFileCount);
            if (count < 0 || count != fileCount)
                throw new Exception("文件数与头部不一致（头 " + fileCount + "，归档 " + count + "）");

            int pos = 12;
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                if (pos + 2 > archive.Length) throw new Exception("归档被截断（条目 " + i + "）");
                int pathLen = archive[pos] | (archive[pos + 1] << 8);
                pos += 2;
                if (pathLen <= 0 || pathLen > 1024 || pos + pathLen + 4 > archive.Length)
                    throw new Exception("归档条目 " + i + " 路径非法或越界");

                string rel = Encoding.UTF8.GetString(archive, pos, pathLen);
                pos += pathLen;

                int size = (int)U32(archive, pos);
                pos += 4;
                if (pos + size > archive.Length) throw new Exception("归档条目 " + i + " 数据越界");

                byte[] data = new byte[size];
                Array.Copy(archive, pos, data, 0, size);
                pos += size;

                if (!IsSafePath(rel)) throw new Exception("归档包含不安全路径：" + rel);
                if (!seen.Add(rel)) throw new Exception("归档包含重复路径：" + rel);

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

            byte[] manifest = null;
            foreach (PackageEntry e in entries)
            {
                if (e.Path == "plugin.json") { manifest = e.Data; break; }
            }
            if (manifest == null) throw new Exception("包内缺少 plugin.json");

            byte[] manifestSha = new byte[32];
            Array.Copy(pkg, OffManifestSha, manifestSha, 0, 32);
            if (!SameBytes(Sha256(manifest), 0, manifestSha, 0, 32))
                throw new Exception("plugin.json 的 SHA-256 与头部不一致");

            string id = FixedString(pkg, OffPluginId, 64);
            string innerId = ExtractJsonString(Encoding.UTF8.GetString(manifest), "id");
            if (innerId != id)
                throw new Exception("plugin.json 的 id（" + innerId + "）与头部（" + id + "）不一致");

            info.Id = id;
            info.Name = FixedString(pkg, OffPluginName, 64);
            info.Version = FixedString(pkg, OffPluginVersion, 32);
            info.FileCount = fileCount;
            info.PayloadSize = (long)payloadSize64;
        }

        private static string ExtractJsonString(string json, string key)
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

        /// <summary>完整校验并安装到 pluginBaseDir/&lt;id&gt;。</summary>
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
                string backup = null;
                if (Directory.Exists(finalDir))
                {
                    if (!overwrite)
                    {
                        throw new Exception("插件 " + info.Id + " 已存在");
                    }
                    backup = finalDir + ".old-" + Guid.NewGuid().ToString("N");
                    Directory.Move(finalDir, backup);
                }

                try
                {
                    Directory.Move(staging, finalDir);
                }
                catch
                {
                    if (backup != null && !Directory.Exists(finalDir)) Directory.Move(backup, finalDir);
                    throw;
                }

                if (backup != null) TryDeleteDir(backup);
                return info;
            }
            finally
            {
                TryDeleteDir(staging);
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
        private readonly Dictionary<string, PackageInfo> m_pkgInfo = new Dictionary<string, PackageInfo>();
        private readonly Dictionary<string, byte[]> m_pkgBytes = new Dictionary<string, byte[]>();

        public MainForm()
        {
            Text = "TYChat 官方插件安装管理器";
            Font = SystemFonts.MessageBoxFont;
            ClientSize = new Size(760, 470);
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

            // ---- 插件列表 ----
            Label listLabel = new Label();
            listLabel.Text = "内置的官方插件：";
            listLabel.Location = new Point(16, 78);
            listLabel.AutoSize = true;
            Controls.Add(listLabel);

            m_list = new ListView();
            m_list.Location = new Point(16, 98);
            m_list.Size = new Size(726, 250);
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

            // ---- 底部 ----
            m_importBtn = new Button();
            m_importBtn.Text = "导入选中插件";
            m_importBtn.Location = new Point(16, 362);
            m_importBtn.Width = 130;
            m_importBtn.Click += OnImport;
            Controls.Add(m_importBtn);

            m_exitBtn = new Button();
            m_exitBtn.Text = "退出";
            m_exitBtn.Location = new Point(658, 362);
            m_exitBtn.Width = 84;
            m_exitBtn.Click += delegate { Close(); };
            Controls.Add(m_exitBtn);

            m_hint = new Label();
            m_hint.Location = new Point(160, 368);
            m_hint.AutoSize = true;
            m_hint.ForeColor = Color.DimGray;
            m_hint.Text = "找到安装目录后，勾选要导入的插件。";
            Controls.Add(m_hint);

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
    }

    // =======================================================================
    // 入口
    // =======================================================================

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool silent = false;
            bool uninstall = false;
            string forcedDir = null;
            foreach (string a in args)
            {
                if (a.Equals("/S", StringComparison.OrdinalIgnoreCase)) silent = true;
                if (a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)) uninstall = true;
                if (a.StartsWith("/DIR=", StringComparison.OrdinalIgnoreCase) && a.Length > 5)
                {
                    forcedDir = a.Substring(5).Trim('"');
                }
            }

            try
            {
                if (silent)
                {
                    RunSilent(forcedDir, uninstall);
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
            catch (Exception ex)
            {
                LogError(ex);
                if (!silent)
                {
                    MessageBox.Show("操作失败：\r\n\r\n" + ex.Message, "TYChat 官方插件安装管理器",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                Environment.Exit(1);
            }
        }

        private static void RunSilent(string forcedDir, bool uninstall)
        {
            string dir = AppLocator.IsValidAppDir(forcedDir) ? forcedDir : AppLocator.Locate();
            if (dir == null) throw new Exception("找不到 TYChat 安装目录（可用 /DIR=<路径> 指定）");

            string baseDir = Path.Combine(dir, "ExPlugin");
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
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                File.WriteAllText(Path.Combine(dir, "officialplugins-setup-error.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" + ex.ToString());
            }
            catch { }
        }
    }
}

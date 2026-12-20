// TYChat Hub 插件安装程序
//
// 职责：
//   1. 找到 TYChat 主程序的安装目录（注册表 → 常见路径 → 手动选择）
//   2. 校验该目录确实是 TYChat（存在 tychat.exe）
//   3. 把内嵌的 Hub 插件解压到 <主程序>\ExPlugin\hub\
//
// 与主安装器的区别：
//   - 不写卸载注册表项（插件由主程序扫描，不单独出现在「应用和功能」）
//   - 不创建快捷方式（入口在主程序的「服务」菜单里）
//   - 支持 /uninstall 删除插件目录

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TYChatHubSetup
{
    internal static class Constants
    {
        public const string PayloadResource = "TYCHAT_HUB_PAYLOAD";
        public const string AppUninstallKey =
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\TYChat";
        public const string PluginId = "hub";
        public const string PluginDisplayName = "TYChat 服务端";
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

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
                // app.manifest 是 asInvoker：目标目录在系统位置（或未指定 /DIR= 时默认 TYChat 目录）才触发 UAC
                bool needAdmin = string.IsNullOrEmpty(forcedDir) || TYChatElevation.Elevation.PathNeedsAdmin(forcedDir);
                if (TYChatElevation.Elevation.EnsureElevatedIfNeeded(needAdmin, args)) return;
                if (uninstall)
                {
                    HubUninstaller.Run(silent, forcedDir);
                }
                else
                {
                    HubInstaller.Run(silent, forcedDir);
                }
            }
            catch (Exception ex)
            {
                LogError(ex);
                if (!silent)
                {
                    MessageBox.Show("操作失败：\r\n\r\n" + ex.Message, "TYChat Hub 安装器",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                Environment.Exit(1);
            }
        }

        private static void LogError(Exception ex)
        {
            try
            {
                string dir = AppContext.BaseDirectory;
                File.WriteAllText(Path.Combine(dir, "hub-setup-error.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" + ex.ToString());
            }
            catch { }
        }
    }

    // =======================================================================
    // 定位主程序
    // =======================================================================
    internal static class AppLocator
    {
        /// <summary>从注册表读主程序安装目录</summary>
        public static string FromRegistry()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(Constants.AppUninstallKey))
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

        /// <summary>常见默认路径</summary>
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

        public static bool IsValidAppDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            try
            {
                return File.Exists(Path.Combine(dir, "tychat.exe"));
            }
            catch { return false; }
        }

        public static string PluginDir(string appDir)
        {
            return Path.Combine(appDir, "ExPlugin", Constants.PluginId);
        }
    }

    // =======================================================================
    // 安装
    // =======================================================================
    internal static class HubInstaller
    {
        public static void Run(bool silent, string forcedDir)
        {
            string appDir = null;

            if (!string.IsNullOrEmpty(forcedDir) && AppLocator.IsValidAppDir(forcedDir))
            {
                appDir = forcedDir;
            }
            else
            {
                appDir = AppLocator.FromRegistry() ?? AppLocator.FromDefaultPaths();
            }

            // 自动找不到时，让用户选目录
            if (appDir == null && !silent)
            {
                MessageBox.Show(
                    "没有自动找到 TYChat 主程序的安装位置。\r\n\r\n" +
                    "请在弹出的窗口里选择 TYChat 的安装目录（含 tychat.exe 的那个文件夹）。",
                    "选择 TYChat 安装目录", MessageBoxButtons.OK, MessageBoxIcon.Information);

                using (FolderBrowserDialog dlg = new FolderBrowserDialog())
                {
                    dlg.Description = "选择 TYChat 安装目录（应包含 tychat.exe）";
                    dlg.ShowNewFolderButton = false;

                    string guess = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TYChat");
                    if (Directory.Exists(guess)) dlg.SelectedPath = guess;

                    if (dlg.ShowDialog() != DialogResult.OK) return;
                    appDir = dlg.SelectedPath;
                }
            }

            if (appDir == null || !AppLocator.IsValidAppDir(appDir))
            {
                if (!silent)
                {
                    MessageBox.Show(
                        "选中的目录里没有找到 tychat.exe。\r\n\r\n" +
                        "请确认选择的是 TYChat 的安装目录。",
                        "目录无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                Environment.Exit(2);
                return;
            }

            string pluginDir = AppLocator.PluginDir(appDir);

            // 已安装则询问
            if (Directory.Exists(pluginDir) && !silent)
            {
                DialogResult r = MessageBox.Show(
                    "检测到 Hub 插件已经安装：\r\n" + pluginDir +
                    "\r\n\r\n是否覆盖安装？",
                    "已安装", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }

            ProgressForm form = null;
            if (!silent)
            {
                form = new ProgressForm("正在安装 TYChat 服务端插件 ...");
                form.Show();
                form.Refresh();
            }

            try
            {
                if (form != null) { form.SetProgress(5, "准备插件目录 ..."); Application.DoEvents(); }

                if (Directory.Exists(pluginDir)) Directory.Delete(pluginDir, true);
                Directory.CreateDirectory(pluginDir);

                ExtractPayload(pluginDir, form);

                if (form != null) { form.SetProgress(100, "完成"); Application.DoEvents(); }
            }
            finally
            {
                if (form != null) { form.Close(); form.Dispose(); }
            }

            if (!silent)
            {
                MessageBox.Show(
                    "TYChat 服务端插件已安装到：\r\n" + pluginDir +
                    "\r\n\r\n请重新启动 TYChat，然后在「服务」菜单里选择「启动服务端」。",
                    "安装完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private static void ExtractPayload(string destDir, ProgressForm form)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream raw = asm.GetManifestResourceStream(Constants.PayloadResource))
            {
                if (raw == null)
                {
                    throw new InvalidOperationException("安装包缺少内嵌数据（TYCHAT_HUB_PAYLOAD）。");
                }

                byte[] data;
                using (MemoryStream ms = new MemoryStream())
                {
                    raw.CopyTo(ms);
                    data = ms.ToArray();
                }

                using (MemoryStream zipStream = new MemoryStream(data))
                using (ZipArchive zip = new ZipArchive(zipStream, ZipArchiveMode.Read))
                {
                    int total = zip.Entries.Count;
                    int done = 0;

                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        string rel = entry.FullName.Replace('/', '\\');
                        if (rel.EndsWith("\\")) continue;

                        string target = Path.Combine(destDir, rel);
                        string parent = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                        {
                            Directory.CreateDirectory(parent);
                        }

                        entry.ExtractToFile(target, true);
                        done++;

                        if (form != null && total > 0)
                        {
                            form.SetProgress(5 + (int)(90.0 * done / total), rel);
                            if (done % 10 == 0) Application.DoEvents();
                        }
                    }
                }
            }
        }
    }

    // =======================================================================
    // 卸载
    // =======================================================================
    internal static class HubUninstaller
    {
        public static void Run(bool silent, string forcedDir)
        {
            string appDir = forcedDir;
            if (string.IsNullOrEmpty(appDir) || !AppLocator.IsValidAppDir(appDir))
            {
                appDir = AppLocator.FromRegistry() ?? AppLocator.FromDefaultPaths();
            }

            if (appDir == null)
            {
                if (!silent)
                {
                    MessageBox.Show("没有找到 TYChat 安装目录，无法卸载插件。",
                        "卸载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                Environment.Exit(2);
                return;
            }

            string pluginDir = AppLocator.PluginDir(appDir);

            if (!Directory.Exists(pluginDir))
            {
                if (!silent)
                {
                    MessageBox.Show("没有检测到已安装的 Hub 插件。",
                        "卸载", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return;
            }

            if (!silent)
            {
                DialogResult r = MessageBox.Show(
                    "确定要卸载 TYChat 服务端插件吗？\r\n\r\n" + pluginDir +
                    "\r\n\r\n注意：Hub 的聊天记录（%APPDATA%\\TYChat）不会被删除。",
                    "卸载插件", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }

            try
            {
                Directory.Delete(pluginDir, true);
            }
            catch (Exception ex)
            {
                if (!silent)
                {
                    MessageBox.Show("删除失败（可能有进程正在使用）：\r\n" + ex.Message +
                        "\r\n\r\n请先关闭正在运行的服务端再重试。",
                        "卸载失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                Environment.Exit(3);
            }

            if (!silent)
            {
                MessageBox.Show("服务端插件已卸载。重启 TYChat 后「服务」菜单会恢复为未安装状态。",
                    "卸载完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
    }

    // =======================================================================
    // 进度窗口
    // =======================================================================
    internal sealed class ProgressForm : Form
    {
        private readonly Label _label;
        private readonly ProgressBar _bar;

        public ProgressForm(string title)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(460, 96);
            ControlBox = false;

            _label = new Label();
            _label.Text = "准备中 ...";
            _label.AutoEllipsis = true;
            _label.SetBounds(14, 12, 432, 18);

            _bar = new ProgressBar();
            _bar.Minimum = 0;
            _bar.Maximum = 100;
            _bar.SetBounds(14, 40, 432, 22);

            Controls.Add(_label);
            Controls.Add(_bar);
        }

        public void SetProgress(int pct, string msg)
        {
            if (pct < 0) pct = 0;
            if (pct > 100) pct = 100;
            _bar.Value = pct;
            if (!string.IsNullOrEmpty(msg)) _label.Text = msg;
        }
    }
}

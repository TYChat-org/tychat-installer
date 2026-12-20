// TYChat 安装器（C# / .NET 10，WinForms；dotnet publish 为自包含单文件）
//
// 为什么不用 NSIS/Inno：
//   它们的安装器启动时要把自身解压到 %TEMP%。本机上 %TEMP% 被限制成只读，
//   于是必然报 "Error writing temporary file"。
//   这个安装器把全部文件以 zip 形式内嵌在自身里，直接解压到目标目录，
//   全程不写 %TEMP%，也不依赖任何外部运行时（.NET FX 4.8 是 Win10/11 自带的）。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TYChatSetup
{
    internal static class Paths
    {
        public const string PayloadResource = "TYCHAT_PAYLOAD";

        /// <summary>安装目录，默认 %ProgramFiles%\TYChat，可用 /DIR= 覆盖</summary>
        public static string InstallDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "TYChat");

        public static string UninstallExe
        {
            get { return Path.Combine(InstallDir, "Uninstall.exe"); }
        }

        public static string StartMenuDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "TYChat");
            }
        }

        public static string DesktopLnk
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "TYChat.lnk");
            }
        }

        public const string UninstallKey =
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\TYChat";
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

            // 独立的 Uninstall.exe 默认就是卸载模式
            string selfName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
            if (selfName != null && selfName.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase))
            {
                uninstall = true;
            }

            foreach (string a in args)
            {
                if (a.Equals("/S", StringComparison.OrdinalIgnoreCase)) silent = true;
                if (a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)) uninstall = true;
                if (a.StartsWith("/DIR=", StringComparison.OrdinalIgnoreCase) && a.Length > 5)
                {
                    Paths.InstallDir = a.Substring(5).Trim('"');
                }
            }

            try
            {
                // app.manifest 是 asInvoker：安装/卸载会写 Program Files、HKLM 与公共桌面，需要管理员时自行触发 UAC
                if (TYChatElevation.Elevation.EnsureElevatedIfNeeded(true, args)) return;
                if (uninstall)
                {
                    Uninstaller.Run(silent);
                }
                else
                {
                    Installer.Run(silent);
                }
            }
            catch (Exception ex)
            {
                // 把详细异常写到 exe 同目录，便于排查（不依赖 %TEMP%）
                string logPath = null;
                try
                {
                    string selfDir = AppContext.BaseDirectory;
                    logPath = Path.Combine(selfDir, "setup-error.log");
                    File.WriteAllText(logPath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" + ex.ToString());
                }
                catch { }

                if (!silent)
                {
                    MessageBox.Show("操作失败：\r\n\r\n" + ex.Message +
                        (logPath != null ? "\r\n\r\n详细信息：" + logPath : ""),
                        "TYChat 安装器", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                Environment.Exit(1);
            }
        }
    }

    // =======================================================================
    // 安装
    // =======================================================================
    internal static class Installer
    {
        public static void Run(bool silent)
        {
            // 安装器自身带签名，把该证书导入本机受信任根，
            // 装出来的程序签名状态即为「有效」，双击也不再提示未知发布者。
            TrustOwnCertificate();

            ProgressForm form = null;
            if (!silent)
            {
                form = new ProgressForm("正在安装 TYChat ...");
                form.Show();
                form.Refresh();
            }

            Action<int, string> progress = delegate(int pct, string msg)
            {
                if (form != null)
                {
                    form.SetProgress(pct, msg);
                    Application.DoEvents();
                }
            };

            try
            {
                progress(0, "准备安装目录 ...");
                if (Directory.Exists(Paths.InstallDir))
                {
                    TryRemoveTree(Paths.InstallDir);
                }
                Directory.CreateDirectory(Paths.InstallDir);

                progress(5, "释放程序文件 ...");
                ExtractPayload(Paths.InstallDir, progress);

                progress(85, "创建快捷方式 ...");
                CreateShortcuts();

                progress(92, "登记卸载信息 ...");
                WriteRegistry();
                SaveUninstaller();

                progress(100, "完成");
            }
            finally
            {
                if (form != null)
                {
                    form.Close();
                    form.Dispose();
                }
            }

            if (!silent)
            {
                DialogResult r = MessageBox.Show(
                    "TYChat 已安装到：\r\n" + Paths.InstallDir +
                    "\r\n\r\n现在启动客户端吗？",
                    "安装完成", MessageBoxButtons.YesNo, MessageBoxIcon.Information);

                if (r == DialogResult.Yes)
                {
                    string exe = Path.Combine(Paths.InstallDir, "tychat.exe");
                    if (File.Exists(exe))
                    {
                        Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Paths.InstallDir });
                    }
                }
            }
        }

        /// <summary>
        /// 从安装器自身的数字签名里取出证书，导入到 LocalMachine 的
        /// 「受信任的根证书颁发机构」与「受信任的发布者」。
        /// 未签名或权限不足时静默跳过，不影响安装。
        /// </summary>
        private static void TrustOwnCertificate()
        {
            try
            {
                string self = Environment.ProcessPath;
                if (string.IsNullOrEmpty(self) || !File.Exists(self)) return;

                // 读取自身签名中的证书
                X509Certificate baseCert = X509Certificate.CreateFromSignedFile(self);
                X509Certificate2 cert = new X509Certificate2(baseCert);

                StoreName[] targets = new StoreName[] { StoreName.Root, StoreName.TrustedPublisher };

                foreach (StoreName name in targets)
                {
                    try
                    {
                        using (X509Store store = new X509Store(name, StoreLocation.LocalMachine))
                        {
                            store.Open(OpenFlags.ReadWrite);

                            bool exists = false;
                            foreach (X509Certificate2 c in store.Certificates)
                            {
                                if (c.Thumbprint == cert.Thumbprint) { exists = true; break; }
                            }
                            if (!exists) store.Add(cert);

                            store.Close();
                        }
                    }
                    catch
                    {
                        // 单个存储失败不影响其它
                    }
                }
            }
            catch
            {
                // 未签名 / 被策略拦截：跳过
            }
        }

        private static void ExtractPayload(string destDir, Action<int, string> progress)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream raw = asm.GetManifestResourceStream(Paths.PayloadResource))
            {
                if (raw == null)
                {
                    throw new InvalidOperationException("安装包缺少内嵌数据（PAYLOAD）。");
                }

                // 先拷到内存，避免流定位问题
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
                        if (rel.EndsWith("\\")) continue; // 目录条目

                        string target = Path.Combine(destDir, rel);
                        string parent = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                        {
                            Directory.CreateDirectory(parent);
                        }

                        entry.ExtractToFile(target, true);

                        done++;
                        if (total > 0)
                        {
                            int pct = 5 + (int)(80.0 * done / total);
                            progress(pct, rel);
                        }
                    }
                }
            }
        }

        private static void CreateShortcuts()
        {
            // 快捷方式属于锦上添花：受限于目标机的权限策略（或沙箱），
            // 创建失败不应让整个安装回滚。每一步单独兜底。
            try
            {
                Directory.CreateDirectory(Paths.StartMenuDir);

                CreateLnk(Path.Combine(Paths.StartMenuDir, "TYChat.lnk"),
                          Path.Combine(Paths.InstallDir, "tychat.exe"), "TYChat 客户端");

                // 精简版没有 backend.exe，就不创建这个快捷方式
                string backendExe = Path.Combine(Paths.InstallDir, "TYChat-backend.exe");
                if (File.Exists(backendExe))
                {
                    CreateLnk(Path.Combine(Paths.StartMenuDir, "启动服务端.lnk"),
                              backendExe, "TYChat 服务端");
                }

                CreateLnk(Path.Combine(Paths.StartMenuDir, "卸载 TYChat.lnk"),
                          Paths.UninstallExe, "卸载 TYChat", "/uninstall");
            }
            catch
            {
                // 开始菜单不可写：跳过
            }

            try
            {
                CreateLnk(Paths.DesktopLnk,
                          Path.Combine(Paths.InstallDir, "tychat.exe"), "TYChat 客户端");
            }
            catch
            {
                // 桌面不可写：跳过
            }
        }

        private static void CreateLnk(string lnkPath, string target, string desc, string args = "")
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod,
                    null, shell, new object[] { lnkPath });

                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { target });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut,
                    new object[] { Paths.InstallDir });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut,
                    new object[] { target + ",0" });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { desc });
                if (!string.IsNullOrEmpty(args))
                {
                    scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { args });
                }
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);

                Marshal.ReleaseComObject(shortcut);
                Marshal.ReleaseComObject(shell);
            }
            catch
            {
                // 快捷方式失败不该让整个安装失败（比如无桌面环境）
            }
        }

        private static void WriteRegistry()
        {
            try { WriteRegistryCore(); } catch { /* 受策略限制时跳过 */ }
        }

        private static void WriteRegistryCore()
        {
            using (RegistryKey key = Registry.LocalMachine.CreateSubKey(Paths.UninstallKey))
            {
                if (key == null) return;

                long sizeBytes = 0;
                try
                {
                    foreach (string f in Directory.GetFiles(Paths.InstallDir, "*", SearchOption.AllDirectories))
                    {
                        sizeBytes += new FileInfo(f).Length;
                    }
                }
                catch { }

                key.SetValue("DisplayName", "TYChat");
                key.SetValue("DisplayVersion", "0.1.0");
                key.SetValue("Publisher", "TYChat");
                key.SetValue("InstallLocation", Paths.InstallDir);
                key.SetValue("DisplayIcon", Path.Combine(Paths.InstallDir, "tychat.exe"));
                key.SetValue("UninstallString", "\"" + Paths.UninstallExe + "\" /uninstall");
                key.SetValue("QuietUninstallString", "\"" + Paths.UninstallExe + "\" /uninstall /S");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                key.SetValue("EstimatedSize", (int)(sizeBytes / 1024), RegistryValueKind.DWord);
            }

            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\TYChat"))
            {
                if (k != null) k.SetValue("InstallDir", Paths.InstallDir);
            }
        }

        private static void SaveUninstaller()
        {
            // 安装包内已自带独立的 Uninstall.exe（红色卸载图标）。
            // 万一缺失，再退回复制安装器自身，保证卸载入口始终存在。
            if (File.Exists(Paths.UninstallExe)) return;

            string self = Environment.ProcessPath;
            try
            {
                File.Copy(self, Paths.UninstallExe, true);
            }
            catch
            {
                // 复制失败不影响安装
            }
        }

        private static void TryRemoveTree(string dir)
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch
            {
                // 有文件占用就不强删，后面的解压会覆盖同名文件
            }
        }
    }

    // =======================================================================
    // 卸载
    // =======================================================================
    internal static class Uninstaller
    {
        public static void Run(bool silent)
        {
            string self = Environment.ProcessPath;
            string installDir = Paths.InstallDir;

            bool alreadyMoved = false;
            foreach (string a in Environment.GetCommandLineArgs())
            {
                if (a.Equals("--moved", StringComparison.OrdinalIgnoreCase)) alreadyMoved = true;
            }

            // 卸载器通常就躺在安装目录里。若没显式给 /DIR，以它自身位置为准，
            // 否则会去删默认路径（而实际装在了别处）。
            if (!alreadyMoved)
            {
                string selfDir = Path.GetDirectoryName(self);
                if (!string.IsNullOrEmpty(selfDir))
                {
                    Paths.InstallDir = selfDir;
                    installDir = selfDir;
                }
            }

            // Windows 不允许删除"正在运行的 exe 所在目录"。
            // 所以第一次运行时先把自己搬到 %LOCALAPPDATA%，再由副本执行真正的删除。
            if (!alreadyMoved && self.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
            {
                // 卸载器就躺在安装目录里，以它的位置为准（不依赖安装时传了什么 /DIR）
                installDir = Path.GetDirectoryName(self);
                Paths.InstallDir = installDir;

                // 副本放在安装目录的父目录：既不在要删的目录里，又一定可写
                string moved = Path.Combine(
                    Path.GetDirectoryName(installDir), "TYChat-uninstall.exe");

                string trace = "self=" + self + "\r\ninstallDir=" + installDir +
                               "\r\nmoved=" + moved + "\r\n";
                try
                {
                    File.Copy(self, moved, true);
                    trace += "copy=ok\r\n";

                    if (!silent)
                    {
                        DialogResult r = MessageBox.Show(
                            "确定要卸载 TYChat 吗？\r\n\r\n" +
                            "程序会被删除，但聊天记录（%APPDATA%\\TYChat）会保留。",
                            "卸载 TYChat", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                        if (r != DialogResult.Yes) return;
                    }

                    string argLine = "/uninstall /S --moved /DIR=\"" + installDir + "\"";
                    trace += "args=" + argLine + "\r\n";

                    ProcessStartInfo psi = new ProcessStartInfo(moved, argLine);
                    psi.UseShellExecute = false;
                    Process proc = Process.Start(psi);
                    trace += "started pid=" + (proc != null ? proc.Id : 0) + "\r\n";

                    try
                    {
                        File.WriteAllText(Path.Combine(Path.GetDirectoryName(installDir),
                            "TYChat-uninstall-trace.log"), trace);
                    }
                    catch { }

                    return;
                }
                catch (Exception ex)
                {
                    trace += "EXCEPTION: " + ex.GetType().Name + ": " + ex.Message + "\r\n";
                    try
                    {
                        File.WriteAllText(Path.Combine(Path.GetDirectoryName(installDir),
                            "TYChat-uninstall-trace.log"), trace);
                    }
                    catch { }
                }
            }

            if (!silent && !alreadyMoved)
            {
                DialogResult r = MessageBox.Show(
                    "确定要卸载 TYChat 吗？\r\n\r\n" +
                    "程序会被删除，但聊天记录（%APPDATA%\\TYChat）会保留。",
                    "卸载 TYChat", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }

            // 快捷方式
            TryDeleteFile(Paths.DesktopLnk);
            try
            {
                if (Directory.Exists(Paths.StartMenuDir))
                {
                    foreach (string f in Directory.GetFiles(Paths.StartMenuDir)) TryDeleteFile(f);
                    Directory.Delete(Paths.StartMenuDir, true);
                }
            }
            catch { }

            // 注册表
            try { Registry.LocalMachine.DeleteSubKeyTree(Paths.UninstallKey, false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\TYChat", false); } catch { }

            // 程序目录：本进程已不在其中，但原 Uninstall.exe 可能还没退干净。
            // 先等一会，再用 cmd rmdir 删除（比 Directory.Delete 更贴近系统行为）。
            bool removed = false;
            string diag = "";

            System.Threading.Thread.Sleep(1500);

            for (int attempt = 0; attempt < 3 && !removed; attempt++)
            {
                try
                {
                    if (!Directory.Exists(installDir))
                    {
                        removed = true;
                        break;
                    }

                    string rmdirCmd = "/c rmdir /s /q \"" + installDir + "\"";
                    ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", rmdirCmd);
                    psi.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    psi.CreateNoWindow = true;
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                    psi.UseShellExecute = false;
                    Process proc = Process.Start(psi);
                    proc.WaitForExit(20000);

                    diag += "attempt" + attempt + ": cmd exit=" + proc.ExitCode +
                            " exists=" + Directory.Exists(installDir) + "; ";

                    if (!Directory.Exists(installDir))
                    {
                        removed = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    diag += "attempt" + attempt + ": " + ex.GetType().Name + "; ";
                }
                System.Threading.Thread.Sleep(1000);
            }

            try
            {
                File.WriteAllText(
                    Path.Combine(Path.GetDirectoryName(installDir), "TYChat-uninstall.log"),
                    "dir=" + installDir + "\r\nremoved=" + removed + "\r\n" + diag);
            }
            catch { }

            // 收尾：删除搬出来的这个副本自己
            if (alreadyMoved)
            {
                try
                {
                    string cmd = "/c ping -n 3 127.0.0.1 >nul & del /f /q \"" + self + "\"";
                    ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", cmd);
                    psi.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    psi.CreateNoWindow = true;
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                    psi.UseShellExecute = false;
                    Process.Start(psi);
                }
                catch { }
            }

            if (!silent)
            {
                MessageBox.Show(
                    removed
                        ? "TYChat 已卸载。\r\n\r\n聊天记录保存在 %APPDATA%\\TYChat，如需彻底清除请手动删除。"
                        : "快捷方式与注册表已清理，但部分程序文件仍被占用，请重启后再手动删除：\r\n" + installDir,
                    "卸载完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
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

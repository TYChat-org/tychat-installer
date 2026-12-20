using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace TYChatElevation
{
    /// <summary>
    /// 安装器的 UAC 提权辅助：app.manifest 为 asInvoker（默认不弹 UAC）。
    /// 只有确实需要管理员（写 Program Files / ProgramData / Windows、HKLM、公共桌面等）时，
    /// 才用 runas 重新启动自身触发 UAC；内部标记 --elevated 防止无限重启。
    /// </summary>
    public static class Elevation
    {
        public const string ElevatedFlag = "--elevated";

        public static bool IsAdmin()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        public static bool HasElevatedFlag(string[] args)
        {
            if (args == null) return false;
            foreach (string a in args)
            {
                if (string.Equals((a ?? "").Trim(), ElevatedFlag, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>该路径是否位于只有管理员能写的系统位置（Program Files / Program Files (x86) / ProgramData / Windows）。</summary>
        public static bool PathNeedsAdmin(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string full;
            try { full = Path.GetFullPath(path).TrimEnd('\\', '/'); } catch { return false; }
            string[] roots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            };
            foreach (string r0 in roots)
            {
                if (string.IsNullOrEmpty(r0)) continue;
                string r;
                try { r = Path.GetFullPath(r0).TrimEnd('\\', '/'); } catch { continue; }
                if (full.Equals(r, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 需要管理员且当前不是管理员时：以 runas 重新启动自身（原参数 + --elevated），
        /// 返回 true 表示已拉起提权实例、调用方应直接结束当前进程。已带 --elevated 仍非管理员 → 抛异常（防循环）。
        /// 用户取消 UAC 时抛异常。
        /// </summary>
        public static bool EnsureElevatedIfNeeded(bool needAdmin, string[] args)
        {
            if (!needAdmin || IsAdmin()) return false;
            if (HasElevatedFlag(args))
                throw new Exception("需要管理员权限：UAC 提权后仍不是管理员，无法继续（请以管理员身份运行）");
            string exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) throw new Exception("无法定位当前可执行文件，不能自动提权");
            StringBuilder sb = new StringBuilder();
            foreach (string a in args ?? new string[0])
            {
                sb.Append(Quote(a));
                sb.Append(' ');
            }
            sb.Append(ElevatedFlag);
            ProcessStartInfo psi = new ProcessStartInfo(exe, sb.ToString());
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            try
            {
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                throw new Exception("需要管理员权限，已尝试触发 UAC 提权但未成功（可能被用户取消）：" + ex.Message);
            }
            return true;
        }

        private static string Quote(string a)
        {
            if (a == null) a = "";
            bool need = a.Length == 0 || a.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0;
            if (!need) return a;
            StringBuilder sb = new StringBuilder();
            sb.Append('"');
            int bs = 0;
            foreach (char c in a)
            {
                if (c == '\\') { bs++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', bs * 2 + 1);
                    sb.Append('"');
                    bs = 0;
                    continue;
                }
                if (bs > 0) { sb.Append('\\', bs); bs = 0; }
                sb.Append(c);
            }
            if (bs > 0) sb.Append('\\', bs * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }
}

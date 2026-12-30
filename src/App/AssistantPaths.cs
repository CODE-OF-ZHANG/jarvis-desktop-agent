using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DesktopAssistant
{
    internal static class AssistantPaths
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetLongPathName(string path, StringBuilder result, int size);

        internal static bool RestrictedName(string name)
        {
            return Regex.IsMatch(Regex.Replace(name ?? "", @"[\s_\-.]", ""),
                @"Desktop(Drawer|Island|Dock|Hud|Suite)|(?<![a-z])Lume", RegexOptions.IgnoreCase);
        }

        internal static bool IsLinked(string path)
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\") || full.IndexOf(':', 2) >= 0) return true;
            for (string p = full; !String.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
            {
                try { if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) return true; }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            return false;
        }

        internal static bool IsProtected(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (IsLinked(full)) return true;
                string parent = full;
                while (!Directory.Exists(parent) && !File.Exists(parent))
                {
                    parent = Path.GetDirectoryName(parent);
                    if (String.IsNullOrEmpty(parent)) return true;
                }
                var buf = new StringBuilder(32768);
                uint n = GetLongPathName(parent, buf, buf.Capacity);
                if (n == 0 || n >= buf.Capacity) return true;
                full = buf + full.Substring(parent.Length);
                if (Regex.IsMatch(full, @"(^|\\)(Lume(\.?(Remake|Desktop))?|Desktop(Drawer|Hud|Island|Dock|Suite))(\s*\\|$)", RegexOptions.IgnoreCase))
                    return true;
                string active = new LumeDataReader().ResolveActiveDataDirectory();
                if (!String.IsNullOrEmpty(active) && (full.TrimEnd('\\') + "\\").StartsWith(
                    Path.GetFullPath(active).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
                for (string p = parent; p != null; p = Path.GetDirectoryName(p))
                {
                    if (File.Exists(Path.Combine(p, "Lume.exe")) || File.Exists(Path.Combine(p, "Lume.Remake.exe")) ||
                        File.Exists(Path.Combine(p, "desktop-clock.json")) && File.Exists(Path.Combine(p, "application-settings.json")))
                        return true;
                }
                return false;
            }
            catch { return true; }
        }

        internal static void PrepareListener(ProcessStartInfo psi, string script)
        {
            bool selfTest = script == typeof(ListenerHost).Assembly.Location && psi.FileName == script &&
                typeof(ListenerHost).Assembly.EntryPoint.DeclaringType.FullName == "DesktopAssistant.Tests";
            if (!selfTest)
            {
                if (!Path.IsPathRooted(psi.FileName) || IsProtected(psi.FileName) || RestrictedName(psi.FileName) ||
                    !Path.GetFileName(psi.FileName).Equals("python.exe", StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(FileVersionInfo.GetVersionInfo(psi.FileName).OriginalFilename, "python.exe", StringComparison.OrdinalIgnoreCase) ||
                    IsProtected(script) || !Path.GetFileName(script).Equals("listen.py", StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("离线识别需要可核验的本机 Python 和 listen.py。");
                psi.Arguments = "-I -B -X utf8 " + psi.Arguments;
            }
            psi.EnvironmentVariables.Clear();
            foreach (string name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "USERPROFILE", "LOCALAPPDATA", "APPDATA" })
                psi.EnvironmentVariables[name] = Environment.GetEnvironmentVariable(name) ?? "";
            psi.EnvironmentVariables["PATH"] = Environment.SystemDirectory;
        }

        public static void RequireWritable(string path)
        {
            if (IsProtected(path))
                throw new UnauthorizedAccessException("助手数据目录必须是独立本地路径，禁止使用 Lume、旧组件目录或目录链接。");
        }

        internal static string DetectDefaultPythonPath()
        {
            return DetectDefaultPythonPath(
                Environment.GetEnvironmentVariable("JARVIS_PYTHON_PATH"),
                Environment.GetEnvironmentVariable("PATH"),
                true);
        }

        internal static string DetectDefaultPythonPath(string envOverride, string pathEnv, bool probeStandardDirs)
        {
            envOverride = (envOverride ?? "").Trim().Trim('"');
            if (IsValidPythonCandidate(envOverride))
                return Path.GetFullPath(envOverride);

            if (!String.IsNullOrWhiteSpace(pathEnv))
            {
                string[] dirs = pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string dir = dirs[i].Trim().Trim('"');
                    if (String.IsNullOrEmpty(dir)) continue;
                    if (dir.IndexOf(@"\WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    string candidate = Path.Combine(dir, "python.exe");
                    if (IsValidPythonCandidate(candidate))
                        return Path.GetFullPath(candidate);
                }
            }

            if (probeStandardDirs)
            {
                string localPrograms = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "Python");
                string found = ProbePythonInstallRoot(localPrograms);
                if (!String.IsNullOrEmpty(found)) return found;

                found = ProbePythonInstallRoot(@"C:\");
                if (!String.IsNullOrEmpty(found)) return found;
            }

            return "";
        }

        private static string ProbePythonInstallRoot(string rootDir)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return "";
                string[] dirs = Directory.GetDirectories(rootDir, "Python3*");
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                for (int i = dirs.Length - 1; i >= 0; i--)
                {
                    string candidate = Path.Combine(dirs[i], "python.exe");
                    if (IsValidPythonCandidate(candidate))
                        return Path.GetFullPath(candidate);
                }
            }
            catch { }
            return "";
        }

        private static bool IsValidPythonCandidate(string path)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(path)) return false;
                if (!Path.IsPathRooted(path) || !File.Exists(path)) return false;
                if (!Path.GetFileName(path).Equals("python.exe", StringComparison.OrdinalIgnoreCase)) return false;
                if (IsProtected(path) || RestrictedName(path)) return false;
                return true;
            }
            catch { return false; }
        }
    }
}

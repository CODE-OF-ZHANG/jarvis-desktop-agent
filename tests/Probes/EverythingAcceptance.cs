#if EVERYTHING_ACCEPTANCE
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;

// 独立编译。只调用已构建的 EverythingQuery.Send，绝不查找默认实例。
internal static class EverythingAcceptance
{
    // 已核实 voidtools 签名的 1.4.1.1032 x64。更换版本需先重新核实 INI 及隔离参数。
    private const string KnownBinary = "D38F48DD60DE6B10F9A132718CCBFDDC171A7A7D1CC88EF2E4CE73C0C43DCD5F";
    private const string WindowClass = "EVERYTHING_TASKBAR_NOTIFICATION";
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, int msg, IntPtr w, IntPtr l);

    // x64 JOBOBJECT_EXTENDED_LIMIT_INFORMATION，未使用的字段清零。
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct Limits
    {
        [FieldOffset(16)] public uint LimitFlags;
        [FieldOffset(40)] public uint ActiveProcessLimit;
    }
    [DllImport("kernel32.dll")] private static extern IntPtr CreateJobObject(IntPtr attrs, string name);
    [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int info, ref Limits limits, int size);
    [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    private static void Confine()
    {
        // 先约束验收程序自身，再启动唯一的子进程。让 Windows 在验收程序退出时关闭作业句柄。
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        var limits = new Limits { LimitFlags = 0x2000 | 8, ActiveProcessLimit = 2 }; // KILL_ON_JOB_CLOSE | ACTIVE_PROCESS
        if (job == IntPtr.Zero || !SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(limits)) ||
            !AssignProcessToJobObject(job, Process.GetCurrentProcess().Handle))
            throw new InvalidOperationException("Cannot isolate child in job. No launch.");
    }

    private static IntPtr Window(string name)
    {
        IntPtr found = FindWindow(WindowClass + "_(" + name + ")", null);
        return found != IntPtr.Zero ? found : FindWindow(WindowClass + " (" + name + ")", null);
    }

    private static bool Owns(Process child, IntPtr window)
    {
        int owner;
        return window != IntPtr.Zero && !child.HasExited &&
            GetWindowThreadProcessId(window, out owner) != 0 && owner == child.Id;
    }

    private static void Probe(string work, string name, string client, string installed)
    {
        string exe = Path.Combine(work, "Everything.exe");
        File.Copy(installed, exe);
        using (var sha = SHA256.Create())
        using (var stream = File.OpenRead(exe))
            if (BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") != KnownBinary)
                throw new InvalidOperationException("Unverified Everything build. No launch.");

        // 只在 EFU 中构造虚拟文件，不创建真实文档。起点包含，次日零点排除。
        string scope = Path.Combine(work, "sample A");
        string early = scope + @"\甲\报告.txt", late = scope + @"\乙\报告.txt";
        string[] files = { early, late, scope + @"\丙\报告.txt", scope + @"\报告.csv", scope + @"2\报告.txt" };
        DateTime day = new DateTime(2026, 2, 18, 0, 0, 0, DateTimeKind.Local);
        var efu = new StringBuilder("Filename,Size,Date Modified,Date Created,Attributes\r\n");
        int[] seconds = { 0, 86399, 86400, 2, 3 };
        for (int i = 0; i < files.Length; i++)
            efu.AppendFormat("\"{0}\",0,{1},{1},32\r\n", files[i], day.AddSeconds(seconds[i]).ToFileTimeUtc());
        string list = Path.Combine(work, "sample.efu");
        File.WriteAllText(list, efu.ToString(), Encoding.UTF8);
        string ini = Path.Combine(work, "Everything-" + name + ".ini");
        string config = String.Join("\r\n", new[] {
            "[Everything]", "app_data=0", "run_as_admin=0", "check_for_updates_on_startup=0",
            "auto_include_fixed_volumes=0", "auto_include_removable_volumes=0",
            "auto_include_fixed_refs_volumes=0", "auto_include_removable_refs_volumes=0",
            "ntfs_volume_guids=", "refs_volume_guids=", "folders=", "filelists=\"" + list + "\"",
            "filelist_monitor_changes=0", "index_date_modified=1", "fast_date_modified_sort=1",
            "service_pipe_name=" + name, "http_server_enabled=0", "etp_server_enabled=0",
            "search_history_enabled=0", "run_history_enabled=0", "ipc=1", "show_tray_icon=0",
            "run_in_background=1", ""
        });
        File.WriteAllText(Path.Combine(work, "Everything.ini"), config, Encoding.UTF8);
        File.WriteAllText(ini, config, Encoding.UTF8);
        if (File.ReadAllText(ini) != config || Window(name) != IntPtr.Zero)
            throw new InvalidOperationException("Isolation check failed. No launch.");
        var query = Assembly.Load(File.ReadAllBytes(client)).GetType("DesktopAssistant.EverythingQuery", true);
        var send = query.GetMethod("Send", BindingFlags.Instance | BindingFlags.NonPublic);
        if (send == null) throw new MissingMethodException("EverythingQuery.Send");
        var start = new ProcessStartInfo(exe, "-instance " + name + " -config \"" + ini + "\" -no-db -startup")
            { UseShellExecute = false, WorkingDirectory = work, WindowStyle = ProcessWindowStyle.Hidden };
        start.EnvironmentVariables.Clear();
        foreach (string key in new[] { "SystemRoot", "WINDIR" }) start.EnvironmentVariables[key] = Environment.GetEnvironmentVariable(key);
        foreach (string key in new[] { "APPDATA", "LOCALAPPDATA", "USERPROFILE", "TMP", "TEMP" }) start.EnvironmentVariables[key] = work;
        Confine();
        using (var child = Process.Start(start))
        {
            IntPtr window = IntPtr.Zero;
            try
            {
                for (int i = 0; i < 100 && !child.HasExited; i++)
                {
                    window = Window(name);
                    if (Owns(child, window)) break;
                    Thread.Sleep(50);
                }
                Func<string, string[]> search = delegate(string text) {
                    if (!Owns(child, window)) throw new InvalidOperationException("No owned IPC window.");
                    var reply = (string[])send.Invoke(Activator.CreateInstance(query, true), new object[] { window, text });
                    if (reply == null) throw new InvalidOperationException("IPC failed. No fallback.");
                    return reply;
                };
                string[] sample = null;
                for (int i = 0; i < 25; i++)
                {
                    sample = search("file: \"" + work + "\\\"");
                    if (sample.Length != 0) break;
                    Thread.Sleep(80);
                }
                if (sample.Length != files.Length || files.Except(sample).Any())
                    throw new InvalidOperationException("Unexpected EFU sample count or paths: " + sample.Length);
                string prefix = "file: \"" + scope + "\\\" ";
                string[] result = search(prefix + "\"报告\" ext:txt dm:2026-02-18..2026-02-18");
                if (!result.SequenceEqual(new[] { late, early }))
                    throw new InvalidOperationException("Scope, date, extension or order mismatch: " + result.Length);
                if (search(prefix + "\"不存在\"").Length != 0) throw new InvalidOperationException("Nonempty miss.");
                Console.WriteLine("PASS V10 Everything 1.4.1.1032 IPC: EFU=5, scoped=2, duplicate names, date bounds, extension, descending order, miss=0.");
            }
            finally
            {
                if (Owns(child, window)) PostMessage(window, 0x400, new IntPtr(4), IntPtr.Zero); // EVERYTHING_IPC_EXIT
                if (!child.WaitForExit(2000)) { child.Kill(); child.WaitForExit(2000); }
                if (!child.HasExited || Window(name) != IntPtr.Zero) throw new InvalidOperationException("Instance did not exit.");
                Console.WriteLine("PASS V10 owned instance exited.");
            }
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 2 || new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            return 3;
        string obj = AppDomain.CurrentDomain.BaseDirectory;
        string name = "V10" + Guid.NewGuid().ToString("N");
        string work = Path.GetFullPath(Path.Combine(obj, name));
        if (Path.GetDirectoryName(work) != obj.TrimEnd('\\') || Directory.Exists(work)) return 3;
        Directory.CreateDirectory(work);
        try { Probe(work, name, args[0], args[1]); return 0; }
        catch (Exception ex) { Console.Error.WriteLine("FAIL V10 " + ex.GetBaseException().Message); return 1; }
        finally
        {
            if ((File.GetAttributes(work) & FileAttributes.ReparsePoint) == 0) Directory.Delete(work, true);
        }
    }
}
#endif

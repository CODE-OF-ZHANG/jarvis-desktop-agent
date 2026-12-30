using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    // 每次运行独立进程组。宿主退出或超时只终止本次创建的进程树。
    internal sealed class FreefallRuntime : IDisposable
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr handle, int level, IntPtr data, int bytes);
        [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

        private readonly FreefallInstallInfo install;
        private readonly string workDir;
        private readonly string guardPath;
        private readonly Func<bool> active;
        private readonly BlockingCollection<string> states = new BlockingCollection<string>();
        private readonly IntPtr job;
        private Process monitor;
        internal volatile bool Paused;
        internal volatile bool Stopped;

        internal FreefallRuntime(FreefallInstallInfo install, SettingsStore store, Func<bool> active)
        {
            this.install = install;
            this.active = active;
            if (!install.IsLiveReady || !Trusted(install.PythonExe))
                throw new InvalidOperationException("未找到可核验的 Freefall 内置 Python。");
            guardPath = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\freefall\guard.py"));
            if (!File.Exists(guardPath) || AssistantPaths.IsLinked(guardPath))
                throw new InvalidOperationException("缺少相对目录 freefall/guard.py。");
            workDir = Path.Combine(store.DataDirectory, "freefall-" + Guid.NewGuid().ToString("N"));
            AssistantPaths.RequireWritable(workDir);
            Directory.CreateDirectory(workDir);
            job = CreateJobObject(IntPtr.Zero, null);
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION.BasicLimitInformation.LimitFlags = KILL_ON_JOB_CLOSE
            byte[] limits = new byte[IntPtr.Size == 8 ? 144 : 112];
            limits[17] = 0x20;
            IntPtr block = Marshal.AllocHGlobal(limits.Length);
            try
            {
                Marshal.Copy(limits, 0, block, limits.Length);
                if (job == IntPtr.Zero || !SetInformationJobObject(job, 9, block, limits.Length))
                {
                    Dispose();
                    throw new InvalidOperationException("无法隔离本次进程组，已停止。");
                }
            }
            finally { Marshal.FreeHGlobal(block); }
        }

        private static bool Trusted(string path)
        {
            if (String.IsNullOrEmpty(path) || AssistantPaths.IsProtected(path)) return false;
            var info = FileVersionInfo.GetVersionInfo(path);
            if (AssistantPaths.RestrictedName(path + "|" + info.OriginalFilename + "|" + info.ProductName)) return false;
            return Path.GetFileName(path) == "python.exe" ? info.OriginalFilename == "python.exe" &&
                info.ProductName == "Python" : Path.GetFileName(path) == "freefall-windows.exe";
        }

        private Process Start(string file, string args, string owner, string url, Action<string> receive)
        {
            if (!active()) throw new OperationCanceledException();
            var info = new ProcessStartInfo(file, args) {
                UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = workDir, RedirectStandardError = true, RedirectStandardOutput = true,
                RedirectStandardInput = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            info.EnvironmentVariables.Clear();
            foreach (string key in new[] { "SystemRoot", "SystemDrive", "WINDIR", "PATHEXT" })
                info.EnvironmentVariables[key] = Environment.GetEnvironmentVariable(key) ?? "";
            info.EnvironmentVariables["PATH"] = Environment.SystemDirectory;
            foreach (string key in new[] { "TEMP", "TMP", "HOME", "USERPROFILE", "LOCALAPPDATA", "APPDATA",
                "FREEFALL_DATA_DIR", "FREEFALL_RUNS_DIR" }) info.EnvironmentVariables[key] = workDir;
            if (owner != null) info.EnvironmentVariables["FREEFALL_OWNER_TOKEN"] = owner;
            if (url != null) info.EnvironmentVariables["FREEFALL_OWNER_BRAIN"] = url;
            var process = new Process { StartInfo = info };
            process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data != null && receive != null) receive(e.Data);
            };
            process.ErrorDataReceived += delegate { }; // 不将原始输出带入日志或界面
            try
            {
                process.Start();
                if (!AssignProcessToJobObject(job, process.Handle))
                    throw new InvalidOperationException("子进程无法加入本次进程组，已停止。");
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                return process;
            }
            catch { CloseChild(process); throw; }
        }

        private static void CloseChild(Process child)
        {
            if (child == null) return;
            try
            {
                if (!child.HasExited)
                {
                    try { child.StandardInput.WriteLine("stop"); child.StandardInput.Flush(); } catch { }
                    if (!child.WaitForExit(300)) { child.Kill(); child.WaitForExit(800); }
                }
            }
            catch { }
            finally { child.Dispose(); }
        }

        private bool Finished(Process process, int timeout)
        {
            var elapsed = Stopwatch.StartNew();
            while (!process.WaitForExit(40))
            {
                if (!active()) throw new OperationCanceledException();
                if (elapsed.ElapsedMilliseconds >= timeout) throw new TimeoutException();
            }
            process.WaitForExit();
            return process.ExitCode == 0;
        }

        internal void VerifyDependencies()
        {
            bool ready = false;
            var proc = Start(install.PythonExe, "-I -B -X utf8 " + FreefallDesktopRunner.QuoteArg(guardPath) +
                " --check", null, null, delegate(string s) { if (s == "ready") ready = true; });
            try
            {
                if (!Finished(proc, 10000) || !ready) throw new InvalidOperationException("Freefall 0.3.2 版本、依赖或原生风险检查不可用。");
            }
            finally { CloseChild(proc); }
        }

        internal void VerifyBackground()
        {
            if (!install.IsBackgroundReady || !Trusted(install.WindowsClientExe))
                throw new InvalidOperationException("后台不可用，缺少可核验的 Windows 客户端。");
            string token = FreefallDesktopRunner.GenerateOwnerTokenHex();
            var endpoint = new TcpListener(IPAddress.Loopback, 0);
            int port;
            try
            {
                endpoint.ExclusiveAddressUse = true;
                endpoint.Start();
                port = ((IPEndPoint)endpoint.LocalEndpoint).Port;
            }
            finally { endpoint.Stop(); }
            string url = "ws://127.0.0.1:" + port + "/v1/session";
            // --yes 会代为同意首帧的数据接收方。握手不传 --yes、--text、API Key 或任何真实画面。
            var brain = Start(install.PythonExe, "-I -B -X utf8 -m freefall.cli serve --host 127.0.0.1 --port " + port +
                " --only-named-hosted --provider fake:demo --decider local --stt-language zh",
                token, null, null);
            Process client = null;
            try
            {
                var started = Stopwatch.StartNew();
                while (!File.Exists(Path.Combine(workDir, ".freefall", "control-" + port + ".json")))
                {
                    if (!active()) throw new OperationCanceledException();
                    if (brain.WaitForExit(40)) throw new InvalidOperationException("本机后台端口不可用，未接管已有服务。");
                    if (started.ElapsedMilliseconds > 10000) throw new TimeoutException();
                }
                bool verified = false, offline = false, noScreen = false;
                client = Start(install.WindowsClientExe, "--fake --mode background --private notepad --brain " +
                    FreefallDesktopRunner.QuoteArg(url), token, url, delegate(string line)
                    {
                        if (line.StartsWith("brain verified:")) verified = true;
                        if (line.StartsWith("hosted services: none")) offline = true;
                        if (line.Contains("no screen sent")) noScreen = true;
                    });
                if (!Finished(client, 5500) || !verified || !offline || !noScreen || brain.HasExited)
                    throw new InvalidOperationException("本机后台客户端身份或隔离状态未核验，已停止。");
            }
            finally { CloseChild(client); CloseChild(brain); }
        }

        internal void StartMonitor()
        {
            monitor = Start(install.PythonExe, "-I -B -X utf8 " + FreefallDesktopRunner.QuoteArg(guardPath) +
                " --monitor", null, null, delegate(string line)
                {
                    if (line == "paused") Paused = true;
                    else if (line == "stopped") Stopped = true;
                    else states.TryAdd(line);
                });
            if (ReadStatus() != "ready") throw new InvalidOperationException("原生风险检查或急停监听不可用。");
        }

        private string ReadStatus()
        {
            var elapsed = Stopwatch.StartNew();
            string status;
            while (!states.TryTake(out status, 35))
            {
                if (Stopped || !active()) throw new OperationCanceledException();
                if (monitor.HasExited) throw new InvalidOperationException("安全监控退出，任务未核验。");
                if (elapsed.ElapsedMilliseconds > 10000) throw new TimeoutException();
            }
            return status;
        }

        private void Send(string message)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(message + "\n");
            monitor.StandardInput.BaseStream.Write(utf8, 0, utf8.Length);
            monitor.StandardInput.BaseStream.Flush();
        }

        internal void Resume()
        {
            Paused = false;
            Send("resume");
            if (ReadStatus() != "resumed") throw new OperationCanceledException();
        }

        internal bool CheckStep(FreefallStep step, string goal)
        {
            if (Paused) return false;
            Send(new JavaScriptSerializer().Serialize(new { goal = goal, target = step.Label, left = step.Left,
                top = step.Top, width = step.Width, height = step.Height, x = step.X, y = step.Y }));
            string status = ReadStatus();
            if (status == "stale") return false;
            if (status == "confirm") throw new InvalidOperationException("Freefall 要求额外确认，任务停止，不会自动授权。");
            if (status != "checked" || monitor.HasExited)
                throw new InvalidOperationException("原生安全检查未通过，未执行该步骤。");
            return !Paused && !Stopped;
        }

        public void Dispose()
        {
            CloseChild(monitor);
            if (job != IntPtr.Zero) CloseHandle(job);
            try
            {
                if (!AssistantPaths.IsLinked(workDir) && !AssistantPaths.IsLinked(Path.Combine(workDir, ".freefall")))
                {
                    string control = Path.Combine(workDir, ".freefall");
                    if (Directory.Exists(control))
                    {
                        foreach (var path in Directory.GetFiles(control, "control-*.json")) File.Delete(path);
                        Directory.Delete(control);
                    }
                    foreach (var path in Directory.GetFiles(workDir, "*.jsonl")) File.Delete(path);
                    Directory.Delete(workDir);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

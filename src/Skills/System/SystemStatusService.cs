using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DesktopAssistant
{
    public enum PcStatusQueryKind
    {
        None = 0,
        Overview = 1,
        DiagnosticLag = 2,
        DiskSpace = 3,
        CpuMemory = 4,
        Network = 5,
        GpuTemp = 6,
        RunningApps = 7
    }

    public sealed class PcDiskInfo
    {
        public string DriveName { get; set; } // e.g. "C:"
        public string Label { get; set; }
        public double FreeGb { get; set; }
        public double TotalGb { get; set; }
        public double UsedPercent { get; set; }
        public bool Ready { get; set; }

        public PcDiskInfo()
        {
            DriveName = "";
            Label = "";
            Ready = true;
        }
    }

    public sealed class PcAppUsageInfo
    {
        public string ProcessName { get; set; }
        public string DisplayName { get; set; }
        public double MemoryMb { get; set; }
        public int InstanceCount { get; set; }
        public bool IsProtected { get; set; }

        public PcAppUsageInfo()
        {
            ProcessName = "";
            DisplayName = "";
        }
    }

    public sealed class PcStatusSnapshot
    {
        public DateTime SampledAtLocal { get; set; }
        public double? CpuPercent { get; set; }
        public int CpuCores { get; set; }
        public string CpuSource { get; set; }

        public double? MemoryPercent { get; set; }
        public double MemoryUsedGb { get; set; }
        public double MemoryTotalGb { get; set; }
        public double MemoryAvailableGb { get; set; }
        public string MemorySource { get; set; }

        public List<PcDiskInfo> Disks { get; set; }
        public string DiskSource { get; set; }

        public bool NetworkConnected { get; set; }
        public string NetworkSummary { get; set; }
        public string NetworkSource { get; set; }

        public List<PcAppUsageInfo> TopApps { get; set; }
        public int TotalProcessCount { get; set; }
        public string ProcessSource { get; set; }

        public string GpuName { get; set; }
        public double? GpuTempCelsius { get; set; }
        public double? GpuLoadPercent { get; set; }
        public string GpuStatus { get; set; }
        public string GpuSource { get; set; }

        public PcStatusSnapshot()
        {
            CpuSource = "Win32 GetSystemTimes";
            MemorySource = "Win32 GlobalMemoryStatusEx";
            Disks = new List<PcDiskInfo>();
            DiskSource = "System.IO.DriveInfo";
            NetworkSummary = "未检测";
            NetworkSource = "System.Net.NetworkInformation";
            TopApps = new List<PcAppUsageInfo>();
            ProcessSource = "System.Diagnostics.Process";
            GpuName = "";
            GpuStatus = "不可用";
            GpuSource = "不可用";
        }
    }

    public interface ISystemStatusProbe
    {
        PcStatusSnapshot Capture(DateTime nowLocal, bool includeGpu);
    }

    /// <summary>
    /// 8.2 本机 Windows 运行状态按需探测器：
    /// 仅读取系统指标与进程名/内存占用，不读取任何窗口正文、不做后台轮询、不截屏。
    /// 不可用传感器（如非 NVIDIA 显卡温度）如实标注不可用，绝不伪造 0。
    /// </summary>
    public sealed class NativeSystemStatusProbe : ISystemStatusProbe
    {
        public static readonly NativeSystemStatusProbe Instance = new NativeSystemStatusProbe();

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        private static readonly HashSet<string> NoiseProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Idle", "System", "Registry", "Memory Compression", "svchost", "smss", "csrss",
            "wininit", "services", "lsass", "fontdrvhost", "dwm", "conhost", "RuntimeBroker",
            "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost",
            "WmiPrvSE", "audiodg", "spoolsv", "MsMpEng", "NisSrv", "SecurityHealthService",
            "ctfmon", "sihost", "taskhostw", "dllhost", "backgroundTaskHost"
        };

        private static readonly Dictionary<string, string> FriendlyNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "chrome", "Chrome" },
            { "msedge", "Edge" },
            { "firefox", "Firefox" },
            { "code", "VS Code" },
            { "weixin", "微信" },
            { "wechat", "微信" },
            { "qq", "QQ" },
            { "qqmusic", "QQ音乐" },
            { "cloudmusic", "网易云音乐" },
            { "wps", "WPS" },
            { "winword", "Word" },
            { "excel", "Excel" },
            { "powerpnt", "PowerPoint" },
            { "devenv", "Visual Studio" },
            { "idea64", "IntelliJ IDEA" },
            { "pycharm64", "PyCharm" },
            { "notepad", "记事本" },
            { "wemeetapp", "腾讯会议" },
            { "feishu", "飞书" },
            { "dingtalk", "钉钉" },
            { "python", "Python" },
            { "node", "Node.js" },
            { "java", "Java" },
            { "javaw", "Java" }
        };

        public PcStatusSnapshot Capture(DateTime nowLocal, bool includeGpu)
        {
            PcStatusSnapshot snap = new PcStatusSnapshot
            {
                SampledAtLocal = nowLocal,
                CpuCores = Environment.ProcessorCount
            };

            snap.CpuPercent = SampleCpuPercent();
            PopulateMemory(snap);
            PopulateDisks(snap);
            PopulateNetwork(snap);
            PopulateTopProcesses(snap);
            if (includeGpu)
            {
                PopulateGpu(snap);
            }
            else
            {
                snap.GpuStatus = "本次未采样";
                snap.GpuSource = "按需";
            }

            return snap;
        }

        private static ulong ToUInt64(FILETIME ft)
        {
            return (((ulong)ft.dwHighDateTime) << 32) | ft.dwLowDateTime;
        }

        private static double? SampleCpuPercent()
        {
            try
            {
                FILETIME idle1, kernel1, user1;
                if (!GetSystemTimes(out idle1, out kernel1, out user1)) return null;
                Thread.Sleep(220);
                FILETIME idle2, kernel2, user2;
                if (!GetSystemTimes(out idle2, out kernel2, out user2)) return null;

                ulong dIdle = ToUInt64(idle2) - ToUInt64(idle1);
                ulong dKernel = ToUInt64(kernel2) - ToUInt64(kernel1);
                ulong dUser = ToUInt64(user2) - ToUInt64(user1);
                ulong total = dKernel + dUser;
                if (total == 0) return null;
                double busy = total > dIdle ? (double)(total - dIdle) : 0.0;
                double pct = (busy / (double)total) * 100.0;
                if (pct < 0.0) pct = 0.0;
                if (pct > 100.0) pct = 100.0;
                return Math.Round(pct, 1);
            }
            catch
            {
                return null;
            }
        }

        private static void PopulateMemory(PcStatusSnapshot snap)
        {
            try
            {
                MEMORYSTATUSEX ms = new MEMORYSTATUSEX();
                ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (!GlobalMemoryStatusEx(ref ms) || ms.ullTotalPhys == 0)
                {
                    snap.MemoryPercent = null;
                    return;
                }
                const double gb = 1024.0 * 1024.0 * 1024.0;
                snap.MemoryTotalGb = Math.Round(ms.ullTotalPhys / gb, 1);
                snap.MemoryAvailableGb = Math.Round(ms.ullAvailPhys / gb, 1);
                snap.MemoryUsedGb = Math.Round((ms.ullTotalPhys - ms.ullAvailPhys) / gb, 1);
                snap.MemoryPercent = Math.Round((double)(ms.ullTotalPhys - ms.ullAvailPhys) * 100.0 / (double)ms.ullTotalPhys, 1);
            }
            catch
            {
                snap.MemoryPercent = null;
            }
        }

        private static void PopulateDisks(PcStatusSnapshot snap)
        {
            try
            {
                DriveInfo[] drives = DriveInfo.GetDrives();
                const double gb = 1024.0 * 1024.0 * 1024.0;
                for (int i = 0; i < drives.Length; i++)
                {
                    DriveInfo d = drives[i];
                    try
                    {
                        if (d.DriveType != DriveType.Fixed || !d.IsReady || d.TotalSize <= 0) continue;
                        double totalGb = Math.Round(d.TotalSize / gb, 1);
                        double freeGb = Math.Round(d.AvailableFreeSpace / gb, 1);
                        double usedPct = Math.Round((double)(d.TotalSize - d.AvailableFreeSpace) * 100.0 / (double)d.TotalSize, 1);
                        string name = (d.Name ?? "").TrimEnd('\\').ToUpperInvariant();
                        snap.Disks.Add(new PcDiskInfo
                        {
                            DriveName = name,
                            Label = d.VolumeLabel ?? "",
                            TotalGb = totalGb,
                            FreeGb = freeGb,
                            UsedPercent = usedPct,
                            Ready = true
                        });
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        private static void PopulateNetwork(PcStatusSnapshot snap)
        {
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                List<string> physicalUp = new List<string>();
                List<string> otherUp = new List<string>();

                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic == null || nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                        continue;

                    string desc = (nic.Description ?? "") + " " + (nic.Name ?? "");
                    bool hasUnicast = false;
                    try
                    {
                        IPInterfaceProperties props = nic.GetIPProperties();
                        if (props != null && props.UnicastAddresses != null && props.UnicastAddresses.Count > 0)
                            hasUnicast = true;
                    }
                    catch { }
                    if (!hasUnicast) continue;

                    string kind = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? "Wi-Fi" : "有线/网络";
                    string speedText = nic.Speed > 0 ? FormatLinkSpeed(nic.Speed) : "";
                    string entry = String.IsNullOrEmpty(speedText)
                        ? String.Format("{0}({1})", nic.Name, kind)
                        : String.Format("{0}({1} {2})", nic.Name, kind, speedText);

                    if (Regex.IsMatch(desc, @"vEthernet|Hyper-V|WSL|VMware|VirtualBox|Loopback|TAP|TUN|Wintun|Clash|Mihomo|sing-box|ZeroTier|Tailscale|\bMeta\b", RegexOptions.IgnoreCase))
                        otherUp.Add(entry);
                    else
                        physicalUp.Add(entry);
                }

                List<string> active = physicalUp.Count > 0 ? physicalUp : otherUp;
                if (active.Count > 0)
                {
                    snap.NetworkConnected = true;
                    snap.NetworkSummary = "已连接（" + String.Join("、", active.Take(2).ToArray()) + "）";
                }
                else
                {
                    snap.NetworkConnected = false;
                    snap.NetworkSummary = "未连接网络";
                }
            }
            catch
            {
                snap.NetworkConnected = false;
                snap.NetworkSummary = "网络状态不可用";
            }
        }

        private static string FormatLinkSpeed(long bps)
        {
            if (bps >= 1000000000L) return Math.Round(bps / 1000000000.0, 1).ToString("0.#", CultureInfo.InvariantCulture) + "Gbps";
            if (bps >= 1000000L) return Math.Round(bps / 1000000.0, 0).ToString("0", CultureInfo.InvariantCulture) + "Mbps";
            return "";
        }

        private static void PopulateTopProcesses(PcStatusSnapshot snap)
        {
            try
            {
                Process[] procs = Process.GetProcesses();
                snap.TotalProcessCount = procs.Length;
                Dictionary<string, PcAppUsageInfo> grouped = new Dictionary<string, PcAppUsageInfo>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < procs.Length; i++)
                {
                    Process p = procs[i];
                    try
                    {
                        string pname = p.ProcessName ?? "";
                        if (String.IsNullOrWhiteSpace(pname) || NoiseProcesses.Contains(pname))
                            continue;
                        long wsBytes = p.WorkingSet64;
                        if (wsBytes <= 0) continue;
                        double mb = wsBytes / (1024.0 * 1024.0);

                        PcAppUsageInfo agg;
                        if (!grouped.TryGetValue(pname, out agg))
                        {
                            string friendly;
                            if (!FriendlyNames.TryGetValue(pname, out friendly)) friendly = pname;
                            string protectReason;
                            bool isProt = AssistantPaths.RestrictedName(pname) ||
                                AppCloser.IsProtectedTarget(pname, pname, "", out protectReason);
                            agg = new PcAppUsageInfo
                            {
                                ProcessName = pname,
                                DisplayName = friendly,
                                IsProtected = isProt
                            };
                            grouped[pname] = agg;
                        }
                        agg.MemoryMb += mb;
                        agg.InstanceCount++;
                    }
                    catch
                    {
                    }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }

                List<PcAppUsageInfo> top = grouped.Values
                    .OrderByDescending(a => a.MemoryMb)
                    .Take(5)
                    .ToList();
                for (int i = 0; i < top.Count; i++)
                    top[i].MemoryMb = Math.Round(top[i].MemoryMb, 0);
                snap.TopApps = top;
            }
            catch
            {
            }
        }

        private static void PopulateGpu(PcStatusSnapshot snap)
        {
            string nvidiaSmi = FindNvidiaSmiPath();
            if (String.IsNullOrEmpty(nvidiaSmi))
            {
                snap.GpuTempCelsius = null;
                snap.GpuStatus = "不可用（未检测到可读取的 NVIDIA 温度接口）";
                snap.GpuSource = "不可用";
                return;
            }

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(
                    nvidiaSmi,
                    "--query-gpu=name,temperature.gpu,utilization.gpu --format=csv,noheader,nounits")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                psi.EnvironmentVariables.Clear();
                foreach (string k in new[] { "SystemRoot", "SystemDrive", "WINDIR" })
                    psi.EnvironmentVariables[k] = Environment.GetEnvironmentVariable(k) ?? "";
                psi.EnvironmentVariables["PATH"] = Environment.SystemDirectory;

                using (Process p = Process.Start(psi))
                {
                    string stdout = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(1500))
                    {
                        try { p.Kill(); } catch { }
                        snap.GpuTempCelsius = null;
                        snap.GpuStatus = "不可用（驱动响应超时）";
                        snap.GpuSource = "nvidia-smi";
                        return;
                    }
                    if (p.ExitCode == 0 && !String.IsNullOrWhiteSpace(stdout))
                    {
                        string firstLine = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0];
                        string[] parts = firstLine.Split(',');
                        if (parts.Length >= 2)
                        {
                            snap.GpuName = parts[0].Trim();
                            double temp;
                            if (Double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out temp))
                            {
                                snap.GpuTempCelsius = Math.Round(temp, 1);
                                snap.GpuStatus = "正常";
                                snap.GpuSource = "nvidia-smi";
                            }
                            double load;
                            if (parts.Length >= 3 && Double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out load))
                            {
                                snap.GpuLoadPercent = Math.Round(load, 1);
                            }
                            if (snap.GpuTempCelsius.HasValue) return;
                        }
                    }
                }
            }
            catch
            {
            }

            snap.GpuTempCelsius = null;
            snap.GpuStatus = "不可用（本机显卡未提供温度读数）";
            snap.GpuSource = "不可用";
        }

        private static string FindNvidiaSmiPath()
        {
            string[] candidates = new[]
            {
                Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
                @"C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe"
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                try
                {
                    if (File.Exists(candidates[i])) return candidates[i];
                }
                catch { }
            }
            return "";
        }
    }

    /// <summary>
    /// 8.2 电脑运行状态查询与诊断文案构造器。
    /// </summary>
    public static class SystemStatusService
    {
        public static PcStatusQueryKind ParseQuery(string rawText, out string requestedDrive)
        {
            requestedDrive = "";
            if (String.IsNullOrWhiteSpace(rawText)) return PcStatusQueryKind.None;
            string t = rawText.Trim().TrimEnd('。', '！', '!', '？', '?', ' ');
            if (t.IndexOf("lume", StringComparison.OrdinalIgnoreCase) >= 0) return PcStatusQueryKind.None;
            if (L2ActionParser.IsNegated(t)) return PcStatusQueryKind.None;

            // 1. 磁盘 / 盘符剩余空间（如「D 盘还剩多少空间」「C盘空间够不够」「硬盘还剩多少」）
            Match driveMatch = Regex.Match(t, @"(?<drv>[A-Za-z])\s*盘.*(?:空间|容量|多大|还剩|剩余|满了|够不够|情况)|(?:查看|查一下|看看)?\s*(?<drv2>[A-Za-z])\s*盘(?:空间|容量|剩余)", RegexOptions.IgnoreCase);
            if (driveMatch.Success)
            {
                string letter = !String.IsNullOrEmpty(driveMatch.Groups["drv"].Value)
                    ? driveMatch.Groups["drv"].Value
                    : driveMatch.Groups["drv2"].Value;
                requestedDrive = letter.ToUpperInvariant() + ":";
                return PcStatusQueryKind.DiskSpace;
            }
            if (Regex.IsMatch(t, @"(?:磁盘|硬盘|存储).*(?:空间|容量|还剩|剩余|状态|情况)|^(?:查看|查一下|看看)?(?:磁盘|硬盘)(?:空间|状态)$"))
                return PcStatusQueryKind.DiskSpace;

            // 2. 卡顿诊断（如「电脑现在卡在哪里」「电脑怎么有点卡」「为什么电脑这么卡」）
            if (Regex.IsMatch(t, @"(?:电脑|系统|机器).*(?:卡在哪里|卡在哪|怎么.*卡|为什么.*卡|好卡|很卡|卡顿|这么慢|变慢)|^怎么(?:突然)?(?:这么|有点)?卡"))
                return PcStatusQueryKind.DiagnosticLag;

            // 3. 显卡温度（必须显式含 显卡/GPU，不抢占天气温度）
            if (Regex.IsMatch(t, @"(?:显卡|GPU).*(?:温度|多少度|热不热|占用|状态)", RegexOptions.IgnoreCase))
                return PcStatusQueryKind.GpuTemp;

            // 4. CPU / 内存占用
            if (Regex.IsMatch(t, @"(?:CPU|处理器|内存).*(?:占用|使用率|用了多少|还剩|剩余|多少|高不高|状态|情况)", RegexOptions.IgnoreCase))
                return PcStatusQueryKind.CpuMemory;

            // 5. 网络连接状态（不抢占「上网查/联网搜索」）
            if (!WebSearchService.IsExplicitWebSearchPhrase(t) &&
                Regex.IsMatch(t, @"(?:电脑|当前|现在)?(?:网络状态|网络连接|联网了吗|有网吗|断网了吗|连上网了吗|网速|网卡状态)"))
                return PcStatusQueryKind.Network;

            // 6. 运行中应用 / 内存大户
            if (Regex.IsMatch(t, @"(?:哪些|什么)(?:应用|软件|程序|进程).*(?:占内存|最占|在运行|开着)|(?:查看|看看)(?:后台|运行中).*(?:应用|进程|内存)"))
                return PcStatusQueryKind.RunningApps;

            // 7. 电脑总体运行状态
            if (Regex.IsMatch(t, @"(?:电脑|系统|本机).*(?:运行状态|健康状态|性能状态|资源占用|负载|状态怎么样|现在怎么样)|^(?:查看|查一下|看看)?(?:电脑状态|系统状态|硬件状态)$"))
                return PcStatusQueryKind.Overview;

            return PcStatusQueryKind.None;
        }

        public static string FormatReply(PcStatusSnapshot snap, PcStatusQueryKind kind, string requestedDrive)
        {
            if (snap == null) return "暂时无法读取电脑运行状态。";
            string ts = snap.SampledAtLocal.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

            if (kind == PcStatusQueryKind.DiskSpace)
            {
                return FormatDiskReply(snap, requestedDrive, ts);
            }

            if (kind == PcStatusQueryKind.GpuTemp)
            {
                if (snap.GpuTempCelsius.HasValue)
                {
                    string name = String.IsNullOrWhiteSpace(snap.GpuName) ? "显卡" : snap.GpuName;
                    string loadText = snap.GpuLoadPercent.HasValue
                        ? ("，占用 " + snap.GpuLoadPercent.Value.ToString("0.#", CultureInfo.InvariantCulture) + "%")
                        : "";
                    return String.Format("{0} 当前温度 {1:0.#}°C{2}（采样 {3}，来源：{4}）。",
                        name, snap.GpuTempCelsius.Value, loadText, ts, snap.GpuSource);
                }
                return String.Format("显卡温度：{0}（采样 {1}）。", snap.GpuStatus, ts);
            }

            if (kind == PcStatusQueryKind.Network)
            {
                return String.Format("网络状态：{0}（采样 {1}，来源：{2}）。",
                    snap.NetworkSummary, ts, snap.NetworkSource);
            }

            if (kind == PcStatusQueryKind.CpuMemory)
            {
                string cpuStr = snap.CpuPercent.HasValue
                    ? (snap.CpuPercent.Value.ToString("0.#", CultureInfo.InvariantCulture) + "%")
                    : "不可用";
                string memStr = snap.MemoryPercent.HasValue
                    ? String.Format("{0:0.#}%（已用 {1:0.#} GB / 共 {2:0.#} GB，剩余 {3:0.#} GB）",
                        snap.MemoryPercent.Value, snap.MemoryUsedGb, snap.MemoryTotalGb, snap.MemoryAvailableGb)
                    : "不可用";
                return String.Format("CPU 占用 {0}（{1} 核），内存占用 {2}（采样 {3}，来源：{4} / {5}）。",
                    cpuStr, snap.CpuCores, memStr, ts, snap.CpuSource, snap.MemorySource);
            }

            if (kind == PcStatusQueryKind.RunningApps)
            {
                if (snap.TopApps == null || snap.TopApps.Count == 0)
                    return String.Format("当前共检测到 {0} 个系统进程，未汇总到高内存用户应用（采样 {1}）。", snap.TotalProcessCount, ts);
                List<string> items = new List<string>();
                for (int i = 0; i < snap.TopApps.Count && i < 5; i++)
                    items.Add(FormatAppItem(snap.TopApps[i]));
                return String.Format("当前内存占用靠前的应用：{0}（共 {1} 个进程，采样 {2}，来源：{3}）。",
                    String.Join("、", items.ToArray()), snap.TotalProcessCount, ts, snap.ProcessSource);
            }

            if (kind == PcStatusQueryKind.DiagnosticLag)
            {
                return FormatDiagnosticReply(snap, ts);
            }

            // Overview
            string cpuOverview = snap.CpuPercent.HasValue
                ? (snap.CpuPercent.Value.ToString("0.#", CultureInfo.InvariantCulture) + "%")
                : "不可用";
            string memOverview = snap.MemoryPercent.HasValue
                ? String.Format("{0:0.#}%（{1:0.#}/{2:0.#} GB）", snap.MemoryPercent.Value, snap.MemoryUsedGb, snap.MemoryTotalGb)
                : "不可用";
            string diskOverview = snap.Disks.Count > 0
                ? String.Join("，", snap.Disks.Take(3).Select(d => String.Format("{0} 剩 {1:0.#} GB", d.DriveName, d.FreeGb)).ToArray())
                : "磁盘信息不可用";
            string gpuOverview = snap.GpuTempCelsius.HasValue
                ? String.Format("{0:0.#}°C", snap.GpuTempCelsius.Value)
                : "不可用";
            string topOverview = (snap.TopApps != null && snap.TopApps.Count > 0)
                ? ("；主要内存占用：" + String.Join("、", snap.TopApps.Take(3).Select(FormatAppItem).ToArray()))
                : "";

            return String.Format("电脑状态（采样 {0}）：CPU {1}，内存 {2}，磁盘 {3}，网络{4}，显卡温度{5}{6}。来源：Windows 本机接口{7}。",
                ts, cpuOverview, memOverview, diskOverview, snap.NetworkSummary, gpuOverview, topOverview,
                snap.GpuTempCelsius.HasValue ? (" + " + snap.GpuSource) : "");
        }

        private static string FormatDiskReply(PcStatusSnapshot snap, string requestedDrive, string ts)
        {
            if (snap.Disks == null || snap.Disks.Count == 0)
                return String.Format("未能读取本机固定磁盘信息（采样 {0}，来源：{1}）。", ts, snap.DiskSource);

            if (!String.IsNullOrEmpty(requestedDrive))
            {
                PcDiskInfo hit = snap.Disks.FirstOrDefault(d =>
                    String.Equals(d.DriveName, requestedDrive, StringComparison.OrdinalIgnoreCase));
                if (hit == null)
                {
                    string existing = String.Join("、", snap.Disks.Select(d => d.DriveName).ToArray());
                    return String.Format("本机未找到 {0} 盘（当前可用磁盘：{1}；采样 {2}，来源：{3}）。",
                        requestedDrive, existing, ts, snap.DiskSource);
                }
                return String.Format("{0} 盘剩余空间 {1:0.#} GB（总容量 {2:0.#} GB，已用 {3:0.#}%；采样 {4}，来源：{5}）。",
                    hit.DriveName, hit.FreeGb, hit.TotalGb, hit.UsedPercent, ts, snap.DiskSource);
            }

            List<string> parts = new List<string>();
            for (int i = 0; i < snap.Disks.Count; i++)
            {
                PcDiskInfo d = snap.Disks[i];
                parts.Add(String.Format("{0} 剩余 {1:0.#} GB / 共 {2:0.#} GB（已用 {3:0.#}%）",
                    d.DriveName, d.FreeGb, d.TotalGb, d.UsedPercent));
            }
            return String.Format("磁盘剩余空间：{0}（采样 {1}，来源：{2}）。",
                String.Join("；", parts.ToArray()), ts, snap.DiskSource);
        }

        private static string FormatDiagnosticReply(PcStatusSnapshot snap, string ts)
        {
            List<string> pressures = new List<string>();
            if (snap.CpuPercent.HasValue && snap.CpuPercent.Value >= 80.0)
                pressures.Add(String.Format("CPU 偏高（{0:0.#}%）", snap.CpuPercent.Value));
            if (snap.MemoryPercent.HasValue && snap.MemoryPercent.Value >= 80.0)
                pressures.Add(String.Format("内存吃紧（{0:0.#}%，剩 {1:0.#} GB）", snap.MemoryPercent.Value, snap.MemoryAvailableGb));
            PcDiskInfo lowDisk = snap.Disks.FirstOrDefault(d => d.FreeGb < 15.0);
            if (lowDisk != null)
                pressures.Add(String.Format("{0} 盘剩余空间偏低（{1:0.#} GB）", lowDisk.DriveName, lowDisk.FreeGb));
            if (snap.GpuTempCelsius.HasValue && snap.GpuTempCelsius.Value >= 82.0)
                pressures.Add(String.Format("显卡温度偏高（{0:0.#}°C）", snap.GpuTempCelsius.Value));

            string cpuStr = snap.CpuPercent.HasValue ? (snap.CpuPercent.Value.ToString("0.#", CultureInfo.InvariantCulture) + "%") : "不可用";
            string memStr = snap.MemoryPercent.HasValue
                ? String.Format("{0:0.#}%（已用 {1:0.#}/{2:0.#} GB）", snap.MemoryPercent.Value, snap.MemoryUsedGb, snap.MemoryTotalGb)
                : "不可用";
            string gpuStr = snap.GpuTempCelsius.HasValue
                ? (snap.GpuTempCelsius.Value.ToString("0.#", CultureInfo.InvariantCulture) + "°C")
                : "不可用";

            StringBuilder sb = new StringBuilder();
            if (pressures.Count > 0)
            {
                sb.Append("单次采样发现可能压力点：").Append(String.Join("、", pressures.ToArray())).Append("。");
            }
            else
            {
                sb.Append("单次采样基础负载未见明显爆满（CPU ").Append(cpuStr)
                  .Append("，内存 ").Append(memStr)
                  .Append("，显卡温度 ").Append(gpuStr).Append("）。");
            }

            if (snap.TopApps != null && snap.TopApps.Count > 0)
            {
                sb.Append("当前内存靠前：")
                  .Append(String.Join("、", snap.TopApps.Take(3).Select(FormatAppItem).ToArray()))
                  .Append("。");
                PcAppUsageInfo closeableTop = snap.TopApps.FirstOrDefault(a => !a.IsProtected && a.MemoryMb >= 500.0);
                if (closeableTop != null)
                {
                    sb.Append("要我先帮你温和关掉不需要的 ").Append(closeableTop.DisplayName).Append(" 窗口吗？");
                }
            }

            sb.Append(String.Format("（采样 {0}，来源：{1}/{2}；仅凭单次读数不能断定唯一原因，可结合任务管理器确认。）",
                ts, snap.CpuSource, snap.MemorySource));
            return sb.ToString();
        }

        private static string FormatAppItem(PcAppUsageInfo app)
        {
            if (app.MemoryMb >= 1024.0)
                return String.Format("{0}({1:0.0} GB)", app.DisplayName, app.MemoryMb / 1024.0);
            return String.Format("{0}({1:0} MB)", app.DisplayName, app.MemoryMb);
        }

        public static string FormatSpokenReply(PcStatusSnapshot snap, PcStatusQueryKind kind, string requestedDrive)
        {
            if (snap == null) return "暂时没读到电脑运行状态。";

            if (kind == PcStatusQueryKind.DiskSpace)
            {
                if (snap.Disks == null || snap.Disks.Count == 0) return "暂时没读到本机磁盘信息。";
                if (!String.IsNullOrEmpty(requestedDrive))
                {
                    PcDiskInfo hit = snap.Disks.FirstOrDefault(d =>
                        String.Equals(d.DriveName, requestedDrive, StringComparison.OrdinalIgnoreCase));
                    if (hit == null)
                        return String.Format("本机没有找到 {0} 盘，目前只有 {1}。",
                            requestedDrive.TrimEnd(':'),
                            String.Join("、", snap.Disks.Select(d => d.DriveName.TrimEnd(':') + "盘").ToArray()));
                    string hint = hit.FreeGb < 20.0 ? "空间有点紧张，建议清理一下。" : "空间还挺宽裕的。";
                    return String.Format("{0}盘目前还剩 {1:0.#} GB，已用百分之{2:0}，{3}",
                        hit.DriveName.TrimEnd(':'), hit.FreeGb, hit.UsedPercent, hint);
                }
                return "磁盘剩余空间：" + String.Join("，", snap.Disks.Take(3).Select(d =>
                    String.Format("{0}盘剩 {1:0.#} GB", d.DriveName.TrimEnd(':'), d.FreeGb)).ToArray()) + "。";
            }

            if (kind == PcStatusQueryKind.GpuTemp)
            {
                if (snap.GpuTempCelsius.HasValue)
                    return String.Format("显卡当前温度 {0:0.#} 度。", snap.GpuTempCelsius.Value);
                return "本机显卡没有提供可读的温度传感器，当前温度不可用。";
            }

            if (kind == PcStatusQueryKind.Network)
            {
                return snap.NetworkConnected ? ("网络正常，" + snap.NetworkSummary + "。") : "目前没有连接到网络。";
            }

            if (kind == PcStatusQueryKind.CpuMemory)
            {
                string cpu = snap.CpuPercent.HasValue ? ("百分之" + snap.CpuPercent.Value.ToString("0.#", CultureInfo.InvariantCulture)) : "不可用";
                string mem = snap.MemoryPercent.HasValue
                    ? String.Format("百分之{0:0.#}，还剩 {1:0.#} GB 可用", snap.MemoryPercent.Value, snap.MemoryAvailableGb)
                    : "不可用";
                return String.Format("现在 CPU 占用{0}，内存占用{1}。", cpu, mem);
            }

            if (kind == PcStatusQueryKind.RunningApps)
            {
                if (snap.TopApps == null || snap.TopApps.Count == 0)
                    return "暂时没有检测到高内存占用的用户应用。";
                return "目前最占内存的是" + String.Join("、", snap.TopApps.Take(3).Select(FormatAppItem).ToArray()) + "。";
            }

            if (kind == PcStatusQueryKind.DiagnosticLag)
            {
                List<string> hot = new List<string>();
                if (snap.CpuPercent.HasValue && snap.CpuPercent.Value >= 80.0)
                    hot.Add("CPU 飙到了百分之" + snap.CpuPercent.Value.ToString("0", CultureInfo.InvariantCulture));
                if (snap.MemoryPercent.HasValue && snap.MemoryPercent.Value >= 80.0)
                    hot.Add("内存占了百分之" + snap.MemoryPercent.Value.ToString("0", CultureInfo.InvariantCulture));
                PcDiskInfo lowDisk = snap.Disks.FirstOrDefault(d => d.FreeGb < 15.0);
                if (lowDisk != null)
                    hot.Add(lowDisk.DriveName.TrimEnd(':') + "盘只剩 " + lowDisk.FreeGb.ToString("0.#", CultureInfo.InvariantCulture) + " GB");
                if (snap.GpuTempCelsius.HasValue && snap.GpuTempCelsius.Value >= 82.0)
                    hot.Add("显卡温度偏高");

                StringBuilder sb = new StringBuilder();
                if (hot.Count > 0)
                    sb.Append("刚帮你测了一下，主要压力在").Append(String.Join("，还有", hot.ToArray())).Append("。");
                else
                    sb.AppendFormat("刚测了一下，CPU 百分之{0}，内存百分之{1}，整体还没明显爆满。",
                        snap.CpuPercent.HasValue ? snap.CpuPercent.Value.ToString("0", CultureInfo.InvariantCulture) : "未知",
                        snap.MemoryPercent.HasValue ? snap.MemoryPercent.Value.ToString("0", CultureInfo.InvariantCulture) : "未知");

                PcAppUsageInfo closeableTop = snap.TopApps != null
                    ? snap.TopApps.FirstOrDefault(a => !a.IsProtected && a.MemoryMb >= 500.0)
                    : null;
                if (closeableTop != null)
                    sb.Append("占用最高的是 ").Append(closeableTop.DisplayName).Append("，要我先帮你温和关掉不需要的窗口吗？");
                else
                    sb.Append("详细读数我放在卡片上了，可以结合任务管理器再观察一下。");
                return sb.ToString();
            }

            // Overview
            string cpuO = snap.CpuPercent.HasValue ? (snap.CpuPercent.Value.ToString("0", CultureInfo.InvariantCulture) + "%") : "不可用";
            string memO = snap.MemoryPercent.HasValue ? (snap.MemoryPercent.Value.ToString("0", CultureInfo.InvariantCulture) + "%") : "不可用";
            PcAppUsageInfo topOne = (snap.TopApps != null && snap.TopApps.Count > 0) ? snap.TopApps[0] : null;
            return String.Format("当前 CPU 占用 {0}，内存 {1}，网络{2}{3}。详细数据已经列在卡片里了。",
                cpuO, memO, snap.NetworkConnected ? "已连接" : "未连接",
                topOne != null ? ("，最占内存的是 " + topOne.DisplayName) : "");
        }

        public static Dictionary<string, object> ToToolPayload(PcStatusSnapshot snap)
        {
            List<Dictionary<string, object>> disks = new List<Dictionary<string, object>>();
            if (snap.Disks != null)
            {
                for (int i = 0; i < snap.Disks.Count; i++)
                {
                    PcDiskInfo d = snap.Disks[i];
                    disks.Add(new Dictionary<string, object>
                    {
                        { "drive", d.DriveName },
                        { "freeGb", d.FreeGb },
                        { "totalGb", d.TotalGb },
                        { "usedPercent", d.UsedPercent }
                    });
                }
            }
            List<Dictionary<string, object>> apps = new List<Dictionary<string, object>>();
            if (snap.TopApps != null)
            {
                for (int i = 0; i < snap.TopApps.Count; i++)
                {
                    PcAppUsageInfo a = snap.TopApps[i];
                    apps.Add(new Dictionary<string, object>
                    {
                        { "name", a.DisplayName },
                        { "memoryMb", a.MemoryMb },
                        { "canSuggestClose", !a.IsProtected }
                    });
                }
            }
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "sampledAtLocal", snap.SampledAtLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
                { "cpuPercent", snap.CpuPercent },
                { "cpuCores", snap.CpuCores },
                { "memoryPercent", snap.MemoryPercent },
                { "memoryUsedGb", snap.MemoryUsedGb },
                { "memoryTotalGb", snap.MemoryTotalGb },
                { "memoryAvailableGb", snap.MemoryAvailableGb },
                { "disks", disks },
                { "networkConnected", snap.NetworkConnected },
                { "networkSummary", snap.NetworkSummary },
                { "gpuName", snap.GpuName },
                { "gpuTempCelsius", snap.GpuTempCelsius },
                { "gpuStatus", snap.GpuStatus },
                { "topApps", apps },
                { "note", "单次采样仅供参考，缺失传感器已标为 null/不可用，禁止将 null 报成 0，也不要仅凭一次采样断定唯一故障原因。" }
            };
        }
    }
}

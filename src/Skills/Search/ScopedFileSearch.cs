using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace DesktopAssistant
{
    internal sealed class ScopedFileSearch
    {
        private const string Prefix = @"^(?:(?:请|帮我)?(?:找一下|搜一下|查找文件|搜索文件|找文件|搜文件|查找项目目录|在.+?(?:查找|搜索|找一下))|(?:Everything\s*搜索)|继续查看|下一页文件|定位第|文件搜索帮助)";
        private const string Help = "请指定一个本地项目目录，例如“查找文件 D:\\项目 昨天 报告 .pdf”。目录含空格时用双引号，也可先说“把工作目录改成 D:\\项目”。";
        private const int Limit = 1024;
        private static readonly Regex Sensitive = new Regex(
            @"(?:^|\\)(?:\.ssh|\.aws|\.gnupg|\.git|\.azure|\.kube|\.env[^\\]*|\.npmrc|\.netrc|id_[^\\]*|account-storage\.json|dynamic-island\.json\.tools)(?:\\|$)|密码|凭据|凭证|密钥|验证码|secret|token|api[-_ ]?key|credential|password|passwd|private[-_ ]?key|\.(?:pfx|p12|pem|key|kdbx?|cer|crt|ppk|jks)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly string[] Documents = { ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".pdf", ".txt", ".md", ".rtf", ".odt", ".csv", ".wps" };
        private readonly List<FileInfo> results = new List<FileInfo>();
        private int shown;
        private string root;
        private string source;
        internal Func<string, string[]> Query = EverythingQuery.Search;

        internal static bool IsCommand(string t) { return Regex.IsMatch(t, Prefix, RegexOptions.IgnoreCase); }

        internal static bool ValidRoot(string path)
        {
            try
            {
                if (String.IsNullOrEmpty(path) || !Regex.IsMatch(path, @"^[a-zA-Z]:[\\/]") ||
                    path.IndexOfAny(new[] { '\r', '\n', '"', '*', '?', '|', '<', '>' }) >= 0 || path.IndexOf(':', 2) >= 0) return false;
                string full = Path.GetFullPath(path).TrimEnd('\\');
                if (full.Length < 4 || Sensitive.IsMatch(full) || new DriveInfo(full.Substring(0,3)).DriveType != DriveType.Fixed)
                    return false;
                return Directory.Exists(full) && !AssistantPaths.IsProtected(full);
            }
            catch { return false; }
        }

        internal static bool InScope(string scope, string path, HashSet<string> checkedFolders = null)
        {
            try
            {
                string prefix = Path.GetFullPath(scope).TrimEnd('\\') + "\\";
                if (String.IsNullOrEmpty(path) || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    || path.IndexOf(':', 2) >= 0 || path.Contains("~") || Sensitive.IsMatch(path)) return false;
                string full = Path.GetFullPath(path);
                if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    !full.Equals(path, StringComparison.OrdinalIgnoreCase) || AssistantPaths.IsLinked(full)) return false;
                // 同一查询内只核对一次目录是否属于 Lume。每个条目仍逐层排除链接，定位时重新核验。
                string folder = Path.GetDirectoryName(full);
                if (checkedFolders == null || !checkedFolders.Contains(folder))
                {
                    if (AssistantPaths.IsProtected(folder)) return false;
                    if (checkedFolders != null) checkedFolders.Add(folder);
                }
                return File.Exists(full);
            }
            catch { return false; }
        }

        internal string Route(string text, DateTime now, Func<string> remembered)
        {
            lock (results)
            {
                if (text == "继续查看" || text == "下一页文件") return Page();
                Match locate = Regex.Match(text, @"^定位第\s*(\d{1,4})\s*项(?:所在文件夹)?$");
                if (locate.Success)
                {
                    int i = Int32.Parse(locate.Groups[1].Value) - 1;
                    if (i < 0 || i >= shown || !InScope(root, results[i].FullName)) return "结果编号无效或文件已移走。";
                    return Reveal(results[i].FullName) ? "已定位所在文件夹。" : "无法定位文件夹。";
                }
                results.Clear();
                shown = 0;
                if (text == "文件搜索帮助") return Help;
                string filter = Regex.Replace(text, @"^(?:请|帮我)?(?:找一下|搜一下|查找文件|搜索文件|找文件|搜文件|查找|Everything\s*搜索|在)", "", RegexOptions.IgnoreCase).Trim();
                Match scope = Regex.Match(filter, @"^(?:""([a-zA-Z]:[\\/][^""]+)""|([a-zA-Z]:[\\/].*?)(?=\s|里|下查找|中搜索|$))");
                if (!scope.Success && filter.Contains(":")) return Help;
                root = scope.Success ? scope.Groups[1].Value + scope.Groups[2].Value : remembered();
                if (!ValidRoot(root)) return "目录不可用或受保护。" + Help;
                root = Path.GetFullPath(root).TrimEnd('\\');
                filter = Regex.Replace(filter.Substring(scope.Length).Trim(), @"^(?:(?:项目|工作)(?:目录|文件夹|项目))?(?:里|下|中)?(?:查找|搜索|找一下)?", "").Trim();
                DateTime? from = null, until = null;
                Match date = Regex.Match(filter, @"(\d{4}-\d{2}-\d{2})(?:\s*(?:至|到|\.\.)\s*(\d{4}-\d{2}-\d{2}))?");
                if (date.Success)
                {
                    DateTime start, end;
                    if (!DateTime.TryParseExact(date.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start) ||
                        !DateTime.TryParseExact(date.Groups[2].Success ? date.Groups[2].Value : date.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end) ||
                        end < start || end == DateTime.MaxValue.Date) return "请检查日期范围。";
                    from = start;
                    until = end.AddDays(1);
                    filter = filter.Replace(date.Value, "");
                }
                else if (filter.Contains("昨天") || filter.Contains("今天"))
                {
                    from = now.Date.AddDays(filter.Contains("昨天") ? -1 : 0);
                    until = from.Value.AddDays(1);
                    filter = Regex.Replace(filter, @"(?:昨|今)天(?:修改过|改过|修改|更新|改动)?的?", "");
                }
                bool docs = filter.EndsWith("文档");
                filter = Regex.Replace(filter, @"(?:文档|文件)$", "").Trim();
                Match extension = Regex.Match(filter, @"(?:\*?\.|(?:扩展名|后缀)(?:为|是)?\s*)([a-zA-Z0-9]{1,12})$");
                string ext = extension.Success ? "." + extension.Groups[1].Value : "";
                if (extension.Success) filter = filter.Substring(0, extension.Index).Trim();
                string needle = Regex.Replace(filter, @"^(?:名为|名字包含|文件名包含|文件名为)\s*", "").Trim(' ', '「', '」', '"');
                if (needle.Length > 100 || Regex.IsMatch(needle, @"[\r\n""*?:|<>/\\]") || Sensitive.IsMatch(needle))
                    return "请指定普通文件名或扩展名，不检索凭证。";
                // 只把结构化的范围和过滤词交给本机 IPC，永不将整句视作 Everything 查询语法。
                string query = "file: \"" + root + "\\\"";
                if (needle.Length != 0) query += " \"" + needle + "\"";
                if (ext != "") query += " ext:" + ext.Substring(1);
                else if (docs) query += " ext:" + String.Join(";", Documents.Select(d => d.Substring(1)));
                if (from.HasValue) query += " dm:" + from.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) +
                    ".." + until.Value.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                string[] indexed = Query(query);
                source = indexed == null ? "Everything 客户端不可用，改用本地限量检索" : "Everything 索引";
                IEnumerable<string> candidates = indexed == null ? EnumerateLocal(root) : indexed;
                var checkedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in candidates.Take(Limit).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (String.IsNullOrWhiteSpace(path)) continue;
                        string name = Path.GetFileName(path);
                        if (name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0 ||
                            (docs && !Documents.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase)) ||
                            (ext.Length != 0 && !name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) || !InScope(root, path, checkedFolders)) continue;
                        var file = new FileInfo(path);
                        if (!file.Exists || (from.HasValue && (file.LastWriteTime < from.Value || file.LastWriteTime >= until.Value))) continue;
                        results.Add(file);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    catch (ArgumentException) { }
                }
                if (indexed != null && indexed.Length >= Limit) source += "（仅核验前 " + Limit + " 条）";
                results.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                return Page();
            }
        }

        private IEnumerable<string> EnumerateLocal(string scope)
        {
            var queue = new Queue<string>();
            queue.Enqueue(scope);
            int visited = 0;
            while (queue.Count != 0)
            {
                string folder = queue.Dequeue();
                if (AssistantPaths.IsProtected(folder) || Sensitive.IsMatch(folder)) continue;
                string[] children;
                try { children = Directory.EnumerateFileSystemEntries(folder).Take(Limit + 1 - visited).ToArray(); }
                catch (UnauthorizedAccessException) { continue; }
                catch (IOException) { continue; }
                foreach (string path in children)
                {
                    if (++visited > Limit) { source += "（仅检查前 " + Limit + " 个条目）"; yield break; }
                    if (Sensitive.IsMatch(path)) continue;
                    if (Directory.Exists(path)) queue.Enqueue(path);
                    else yield return path;
                }
            }
        }

        private string Page()
        {
            if (results.Count == 0) return (source ?? "文件搜索") + "，没有匹配的文件。";
            if (shown >= results.Count) return "已显示全部结果。";
            var sb = new StringBuilder(source);
            int end = Math.Min(shown + 10, results.Count);
            for (; shown < end; shown++)
            {
                var file = results[shown];
                sb.AppendFormat("\r\n{0}. {1:yyyy-MM-dd HH:mm}  {2}", shown + 1, file.LastWriteTime, file.FullName);
            }
            sb.Append("\r\n可说“定位第 1 项”查看所在文件夹。");
            if (shown < results.Count) sb.Append("输入“继续查看”翻页。");
            return sb.ToString();
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHParseDisplayName(string path, IntPtr bind, out IntPtr pidl, uint attrs, IntPtr requested);
        [DllImport("shell32.dll")]
        private static extern int SHOpenFolderAndSelectItems(IntPtr pidl, uint count, IntPtr items, uint flags);
        private static bool Reveal(string path)
        {
            IntPtr id;
            if (SHParseDisplayName(path, IntPtr.Zero, out id, 0, IntPtr.Zero) != 0 || id == IntPtr.Zero) return false;
            try { return SHOpenFolderAndSelectItems(id, 0, IntPtr.Zero, 0) == 0; }
            finally { Marshal.FreeCoTaskMem(id); }
        }
    }

    // Everything 1.4.1 QUERY2W/LIST2，内存通信，仅向现有交互会话查询完整路径。
    internal sealed class EverythingQuery : NativeWindow
    {
        private const int CopyData = 0x4a, Query2W = 18, RequestFullPath = 4, SortModifiedDesc = 14;
        private readonly int token = Guid.NewGuid().GetHashCode() & 0x7fffffff;
        private bool received;
        private string[] names;
        [StructLayout(LayoutKind.Sequential)]
        private struct Packet { internal IntPtr Id; internal int Count; internal IntPtr Data; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr from, ref Packet data, int flags, int timeout, out IntPtr result);

        internal static string[] Search(string query)
        {
            IntPtr hwnd = FindWindow("EVERYTHING_TASKBAR_NOTIFICATION", null);
            if (hwnd == IntPtr.Zero) return null;
            string[] answer = null;
            var thread = new Thread(new ThreadStart(delegate
            {
                try
                {
                    int pid;
                    GetWindowThreadProcessId(hwnd, out pid);
                    using (var p = Process.GetProcessById(pid))
                    {
                        var v = p.MainModule.FileVersionInfo;
                        if (!p.ProcessName.Equals("Everything", StringComparison.OrdinalIgnoreCase) ||
                            v.FileMajorPart < 1 || v.FileMajorPart == 1 && (v.FileMinorPart < 4 || v.FileMinorPart == 4 && v.FileBuildPart < 1)) return;
                    }
                    answer = new EverythingQuery().Send(hwnd, query);
                }
                catch { }
            }));
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return thread.Join(2500) ? answer : null;
        }

        internal string[] Send(IntPtr hwnd, string query)
        {
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
            try
            {
                byte[] wire;
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(unchecked((int)Handle.ToInt64()));
                    writer.Write(token);
                    writer.Write(0);
                    writer.Write(0);
                    writer.Write(1024);
                    writer.Write(RequestFullPath);
                    writer.Write(SortModifiedDesc);
                    writer.Write(Encoding.Unicode.GetBytes(query + "\0"));
                    wire = stream.ToArray();
                }
                var pinned = GCHandle.Alloc(wire, GCHandleType.Pinned);
                try
                {
                    var data = new Packet { Id = new IntPtr(Query2W), Count = wire.Length, Data = pinned.AddrOfPinnedObject() };
                    IntPtr ok;
                    if (SendMessageTimeout(hwnd, CopyData, Handle, ref data, 2, 550, out ok) == IntPtr.Zero || ok == IntPtr.Zero) return null;
                }
                finally { pinned.Free(); }
                var timer = Stopwatch.StartNew();
                while (!received && timer.ElapsedMilliseconds < 1600) { Application.DoEvents(); Thread.Sleep(8); }
                return names;
            }
            finally { DestroyHandle(); }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg != CopyData || message.LParam == IntPtr.Zero) { base.WndProc(ref message); return; }
            var packet = (Packet)Marshal.PtrToStructure(message.LParam, typeof(Packet));
            if (packet.Id != new IntPtr(token) || packet.Count < 20 || packet.Count > 2 * 1024 * 1024 || packet.Data == IntPtr.Zero) return;
            byte[] bytes = new byte[packet.Count];
            Marshal.Copy(packet.Data, bytes, 0, bytes.Length);
            names = ParseReply(bytes);
            received = true;
            message.Result = new IntPtr(1);
        }

        internal static string[] ParseReply(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 20 || BitConverter.ToInt32(bytes, 12) != RequestFullPath) return null;
            int count = BitConverter.ToInt32(bytes, 4);
            if (count < 0 || count > 1024 || bytes.Length < 20 + count * 8) return null;
            var paths = new List<string>();
            for (int i = 0; i < count; i++)
            {
                int offset = BitConverter.ToInt32(bytes, 24 + i * 8);
                if (offset < 20 + count * 8 || offset > bytes.Length - 6) return null;
                int length = BitConverter.ToInt32(bytes, offset);
                if (length < 1 || length > (bytes.Length - offset - 6) / 2 || BitConverter.ToUInt16(bytes, offset + 4 + 2 * length) != 0) return null;
                paths.Add(Encoding.Unicode.GetString(bytes, offset + 4, 2 * length));
            }
            return paths.ToArray();
        }
    }
}

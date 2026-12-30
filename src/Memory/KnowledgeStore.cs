using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    // §8.11 知识库问答、§8.14 工作空间、§8.15 本机存储的底座。
    // 本文件只做「存储 + 授权 + 检索」，不参与路由，也绝不执行资料正文里的任何指令。
    internal enum KnowledgeSourceKind
    {
        Folder = 0,
        Document = 1,
        Note = 2
    }

    internal sealed class KnowledgeWorkspace
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string CreatedAtLocal { get; set; }
        public bool Shared { get; set; }
    }

    internal sealed class KnowledgeSource
    {
        public string Id { get; set; }
        public string WorkspaceId { get; set; }
        public string Kind { get; set; } // folder | document | note
        public string Path { get; set; }
        public string Label { get; set; }
        public string GrantedAtLocal { get; set; }
        public string NoteId { get; set; }
    }

    internal sealed class KnowledgeNote
    {
        public string Id { get; set; }
        public string WorkspaceId { get; set; }
        public string Title { get; set; }
        public string Conclusion { get; set; }
        public string Body { get; set; }
        public string Divergence { get; set; }
        public string OpenItems { get; set; }
        public string CreatedAtLocal { get; set; }
        public string UpdatedAtLocal { get; set; }
        public List<string> SourceIds { get; set; }
    }

    internal sealed class KnowledgeSearchResult
    {
        public string SourceId { get; set; }
        public string WorkspaceId { get; set; }
        public string FileName { get; set; }
        public string Path { get; set; }
        public string Version { get; set; }
        public int LineStart { get; set; }
        public int LineEnd { get; set; }
        public string Snippet { get; set; }
        public double Score { get; set; }
    }

    internal sealed class KnowledgeOperationResult
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public string Detail { get; set; }

        internal KnowledgeOperationResult() { Message = ""; Detail = ""; }
    }

    internal sealed class KnowledgeLoadResult
    {
        public bool LoadedWithCorruption { get; set; }
        public string Message { get; set; }
        public List<string> CorruptedFiles { get; set; }

        internal KnowledgeLoadResult() { Message = ""; CorruptedFiles = new List<string>(); }
    }

    // 与 F5 PersonalFile 相同的「当前用户 DPAPI + 原子写入」方式，
    // 额外保留损坏原文件，并允许知识正文超过 PersonalFile 的 1 MiB 限制（§8.15）。
    internal sealed class ProtectedJsonFile<T>
    {
        private readonly string path;
        private readonly byte[] entropy;
        private readonly int maxBytes;
        private bool corruptedPreserved;

        internal ProtectedJsonFile(string root, string name, int maxBytes)
        {
            path = Path.Combine(root, name + ".bin");
            entropy = Encoding.UTF8.GetBytes("DesktopAssistant." + name + ".v1");
            this.maxBytes = maxBytes;
        }

        internal string FilePath { get { return path; } }
        internal bool Exists { get { return File.Exists(path); } }
        internal bool Corrupted { get { return corruptedPreserved; } }

        internal Dictionary<string, T> Read()
        {
            corruptedPreserved = false;
            if (AssistantPaths.IsProtected(path)) throw new UnauthorizedAccessException();
            if (!Exists) return new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
            long length = new FileInfo(path).Length;
            if (length > maxBytes)
            {
                corruptedPreserved = true;
                throw new InvalidDataException("文件超出允许大小（" + length + " 字节），原文件已保留。");
            }
            byte[] plain;
            try
            {
                plain = ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException)
            {
                corruptedPreserved = true;
                throw new InvalidDataException("解密失败，原文件已保留。");
            }
            Dictionary<string, T> values;
            try
            {
                values = new JavaScriptSerializer { MaxJsonLength = maxBytes }
                    .Deserialize<Dictionary<string, T>>(Encoding.UTF8.GetString(plain));
            }
            catch (Exception)
            {
                corruptedPreserved = true;
                throw new InvalidDataException("内容格式异常，原文件已保留。");
            }
            if (values == null || values.Any(pair => String.IsNullOrWhiteSpace(pair.Key) || pair.Value == null))
            {
                corruptedPreserved = true;
                throw new InvalidDataException("内容存在空项，原文件已保留。");
            }
            return new Dictionary<string, T>(values, StringComparer.OrdinalIgnoreCase);
        }

        internal void Save(Dictionary<string, T> values)
        {
            if (AssistantPaths.IsProtected(path)) throw new UnauthorizedAccessException();
            if (corruptedPreserved) throw new InvalidDataException("原文件已损坏并被保留，请修复或移除后再保存。");
            byte[] plain = Encoding.UTF8.GetBytes(
                new JavaScriptSerializer { MaxJsonLength = maxBytes }.Serialize(values));
            byte[] encrypted = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
            if (encrypted.Length > maxBytes) throw new InvalidDataException("内容超出允许大小，未写入。");
            SettingsStore.WriteAllBytesAtomic(path, encrypted);
        }
    }

    // 工作空间隔离 + 资料来源授权 + 删除遗忘 + 损坏文件保留的本机存储与检索。
    internal sealed class KnowledgeStore
    {
        internal const int MaxMetaBytes = 4 * 1024 * 1024;
        internal const int MaxNoteBytes = 32 * 1024 * 1024;
        internal const int MaxNoteChars = 200000;

        private readonly string root;
        private readonly ProtectedJsonFile<KnowledgeWorkspace> workspaceFile;
        private readonly ProtectedJsonFile<KnowledgeSource> sourceFile;
        private readonly ProtectedJsonFile<KnowledgeNote> noteFile;
        private readonly ProtectedJsonFile<string> stateFile;
        private readonly KnowledgeIndex index;
        private readonly Func<DateTime> now;
        private readonly string mutexName;
        private readonly List<KnowledgeSearchResult> lastResults = new List<KnowledgeSearchResult>();

        private Dictionary<string, KnowledgeWorkspace> workspaces = new Dictionary<string, KnowledgeWorkspace>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, KnowledgeSource> sources = new Dictionary<string, KnowledgeSource>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, KnowledgeNote> notes = new Dictionary<string, KnowledgeNote>(StringComparer.OrdinalIgnoreCase);
        private string currentWorkspaceId = "";

        internal KnowledgeStore(string dataDirectory, Func<DateTime> clock)
        {
            if (String.IsNullOrWhiteSpace(dataDirectory)) throw new ArgumentException("缺少助手数据目录。");
            root = Path.GetFullPath(dataDirectory);
            now = clock ?? (() => DateTime.Now);
            workspaceFile = new ProtectedJsonFile<KnowledgeWorkspace>(root, "knowledge_workspaces", MaxMetaBytes);
            sourceFile = new ProtectedJsonFile<KnowledgeSource>(root, "knowledge_sources", MaxMetaBytes);
            noteFile = new ProtectedJsonFile<KnowledgeNote>(root, "knowledge_notes", MaxNoteBytes);
            stateFile = new ProtectedJsonFile<string>(root, "knowledge_state", 64 * 1024);
            index = new KnowledgeIndex(root, now);
            using (var sha = SHA256.Create())
                mutexName = @"Local\DesktopAssistant.Knowledge." + BitConverter.ToString(sha.ComputeHash(
                    Encoding.UTF8.GetBytes(root.TrimEnd('\\').ToUpperInvariant())));
        }

        internal string Root { get { return root; } }
        internal string CurrentWorkspaceId { get { return currentWorkspaceId; } }
        internal List<KnowledgeSearchResult> LastResults { get { return lastResults; } }

        // ---------- 读取 ----------

        internal KnowledgeLoadResult Load()
        {
            var result = new KnowledgeLoadResult();
            var errors = new List<string>();
            using (MutexScope scope = Enter())
            {
                workspaces = ReadMap(workspaceFile, "工作空间", errors);
                sources = ReadMap(sourceFile, "资料来源", errors);
                notes = ReadMap(noteFile, "知识笔记", errors);
                currentWorkspaceId = ReadCurrentWorkspace(errors);
                index.Load();
            }
            if (workspaceFile.Corrupted) result.CorruptedFiles.Add(workspaceFile.FilePath);
            if (sourceFile.Corrupted) result.CorruptedFiles.Add(sourceFile.FilePath);
            if (noteFile.Corrupted) result.CorruptedFiles.Add(noteFile.FilePath);
            if (stateFile.Corrupted) result.CorruptedFiles.Add(stateFile.FilePath);
            if (index.Corrupted) result.CorruptedFiles.Add(index.CorruptedPath ?? index.IndexPath);
            if (errors.Count > 0)
            {
                result.LoadedWithCorruption = true;
                result.Message = String.Join("；", errors);
            }
            return result;
        }

        internal List<string> CorruptedFiles()
        {
            var list = new List<string>();
            if (workspaceFile.Corrupted) list.Add(workspaceFile.FilePath);
            if (sourceFile.Corrupted) list.Add(sourceFile.FilePath);
            if (noteFile.Corrupted) list.Add(noteFile.FilePath);
            if (stateFile.Corrupted) list.Add(stateFile.FilePath);
            if (index.Corrupted) list.Add(index.CorruptedPath ?? index.IndexPath);
            return list;
        }

        private static Dictionary<string, T> ReadMap<T>(ProtectedJsonFile<T> file, string label, List<string> errors)
        {
            try { return file.Read(); }
            catch (UnauthorizedAccessException) { errors.Add(label + "存储访问受限，原文件未改动。"); }
            catch (Exception ex) { errors.Add(label + "读取失败（已保留原文件）：" + ex.Message); }
            return new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        }

        private string ReadCurrentWorkspace(List<string> errors)
        {
            Dictionary<string, string> state = ReadMap(stateFile, "工作空间状态", errors);
            string id;
            return state.TryGetValue("current", out id) ? (id ?? "") : "";
        }

        // ---------- 工作空间 ----------

        internal KnowledgeOperationResult CreateWorkspace(string name, out string workspaceId)
        {
            workspaceId = "";
            string clean = (name ?? "").Trim();
            if (!Regex.IsMatch(clean, @"^[\p{L}\p{N} _-]{1,32}$") ||
                Regex.IsMatch(clean, @"^(?:不要|别|怎么|如何|请问|记住|忘记|组合|查找|搜索|打开|关闭|退出|全部|所有|知识库|资料)$"))
                return Fail("工作空间名称无效，请换一个具体名称。");
            using (MutexScope scope = Enter())
            {
                if (workspaces.Values.Any(w => w.Name.Equals(clean, StringComparison.OrdinalIgnoreCase)))
                    return Fail("已存在同名工作空间。");
                string id = "ws_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                workspaces[id] = new KnowledgeWorkspace
                {
                    Id = id,
                    Name = clean,
                    CreatedAtLocal = Stamp(),
                    Shared = false
                };
                if (!SaveWorkspaces()) return Fail("保存工作空间失败，原文件保持不变。");
                workspaceId = id;
                if (currentWorkspaceId == "")
                {
                    currentWorkspaceId = id;
                    SaveCurrentWorkspace();
                }
                return Ok("已创建工作空间“" + clean + "”。");
            }
        }

        internal List<KnowledgeWorkspace> ListWorkspaces()
        {
            return workspaces.Values.OrderBy(w => w.CreatedAtLocal).ToList();
        }

        internal KnowledgeOperationResult SwitchWorkspace(string workspaceId)
        {
            using (MutexScope scope = Enter())
            {
                if (!workspaces.ContainsKey(workspaceId ?? "")) return Fail("工作空间不存在。");
                currentWorkspaceId = workspaceId;
                lastResults.Clear(); // 切换时清除旧检索结果与临时指代
                if (!SaveCurrentWorkspace()) return Fail("保存当前工作空间失败，原文件保持不变。");
                return Ok("已切换到工作空间“" + workspaces[workspaceId].Name + "”。");
            }
        }

        // ---------- 资料来源授权 ----------

        internal KnowledgeOperationResult GrantSource(string workspaceId, string path, KnowledgeSourceKind kind, out string sourceId)
        {
            sourceId = "";
            using (MutexScope scope = Enter())
            {
                if (!workspaces.ContainsKey(workspaceId ?? "")) return Fail("工作空间不存在。");
                string full;
                string label;
                if (kind == KnowledgeSourceKind.Folder)
                {
                    if (!ScopedFileSearch.ValidRoot(path)) return Fail("目录不可用或受保护，未授权。");
                    full = Path.GetFullPath(path).TrimEnd('\\');
                    label = Path.GetFileName(full);
                }
                else if (kind == KnowledgeSourceKind.Document)
                {
                    if (String.IsNullOrWhiteSpace(path)) return Fail("请指定具体文档路径。");
                    string candidate;
                    try { candidate = Path.GetFullPath(path); }
                    catch { return Fail("文档路径无效，未授权。"); }
                    string folder = Path.GetDirectoryName(candidate);
                    if (String.IsNullOrEmpty(folder) || !ScopedFileSearch.ValidRoot(folder))
                        return Fail("文档所在目录不可用或受保护，未授权。");
                    if (!ScopedFileSearch.InScope(folder, candidate)) return Fail("文档不在可用目录内，未授权。");
                    full = candidate;
                    label = Path.GetFileName(candidate);
                }
                else return Fail("请指定资料来源类型。");

                bool duplicated = sources.Values.Any(s => s.WorkspaceId.Equals(workspaceId, StringComparison.OrdinalIgnoreCase)
                    && s.Kind.Equals(KindText(kind), StringComparison.OrdinalIgnoreCase)
                    && String.Equals(s.Path ?? "", full, StringComparison.OrdinalIgnoreCase));
                if (duplicated) return Fail("该资料来源已在本工作空间授权。");

                string id = "src_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                sources[id] = new KnowledgeSource
                {
                    Id = id,
                    WorkspaceId = workspaceId,
                    Kind = KindText(kind),
                    Path = full,
                    Label = label,
                    GrantedAtLocal = Stamp()
                };
                if (!SaveSources()) return Fail("保存资料来源失败，原文件保持不变。");
                sourceId = id;
                KnowledgeIndexBuildResult built = null;
                try { built = RefreshIndex(workspaceId); } catch { }
                string detail = "已授权：" + label + "。";
                if (built != null && built.UnsupportedFiles.Count > 0)
                    detail += " 暂不支持解析：" + String.Join("、", built.UnsupportedFiles.ToArray()) + "。";
                if (built != null && built.FailedFiles.Count > 0)
                    detail += " 解析失败：" + String.Join("、", built.FailedFiles.ToArray()) + "。";
                return Ok(detail);
            }
        }

        internal List<KnowledgeSource> ListSources(string workspaceId)
        {
            return sources.Values
                .Where(s => s.WorkspaceId.Equals(workspaceId ?? "", StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s.GrantedAtLocal).ToList();
        }

        // 撤销授权：立即停止引用并清除派生索引，绝不删除源文件。
        internal KnowledgeOperationResult RevokeSource(string workspaceId, string sourceId)
        {
            using (MutexScope scope = Enter())
            {
                KnowledgeSource source;
                if (!sources.TryGetValue(sourceId ?? "", out source)) return Fail("未找到该资料来源。");
                if (!source.WorkspaceId.Equals(workspaceId ?? "", StringComparison.OrdinalIgnoreCase))
                    return Fail("该资料来源不属于当前工作空间。");
                // 先清派生索引再撤授权：即使后续落盘失败，也不会留下仍可检索的派生内容。
                index.PurgeSource(sourceId);
                try { index.Save(); } catch { } // 索引可重建，检索时仍按当前授权二次过滤
                sources.Remove(sourceId);
                if (!SaveSources()) return Fail("保存资料来源失败，原文件保持不变。");
                lastResults.RemoveAll(r => r.SourceId.Equals(sourceId, StringComparison.OrdinalIgnoreCase));
                return Ok("已撤销“" + (source.Label ?? "") + "”的授权，派生索引已清除，源文件未删除。");
            }
        }

        // ---------- 知识笔记 ----------

        internal KnowledgeOperationResult SaveNote(string workspaceId, string title, string conclusion, string body,
            string divergence, string openItems, IList<string> sourceIds, out string noteId)
        {
            noteId = "";
            using (MutexScope scope = Enter())
            {
                if (!workspaces.ContainsKey(workspaceId ?? "")) return Fail("工作空间不存在。");
                string cleanTitle = (title ?? "").Trim();
                if (cleanTitle.Length == 0 || cleanTitle.Length > 64) return Fail("笔记标题需为 1-64 个字符。");
                string cleanBody = body ?? "";
                if (cleanBody.Length > MaxNoteChars) return Fail("笔记正文过长，未保存。");
                var referenced = new List<string>();
                foreach (string sid in sourceIds ?? new List<string>())
                {
                    KnowledgeSource src;
                    if (!sources.TryGetValue(sid ?? "", out src)) return Fail("引用的资料来源不存在。");
                    if (!src.WorkspaceId.Equals(workspaceId, StringComparison.OrdinalIgnoreCase))
                        return Fail("只能引用当前工作空间内的资料来源。");
                    referenced.Add(src.Id);
                }
                string id = "kn_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                notes[id] = new KnowledgeNote
                {
                    Id = id,
                    WorkspaceId = workspaceId,
                    Title = cleanTitle,
                    Conclusion = conclusion ?? "",
                    Body = cleanBody,
                    Divergence = divergence ?? "",
                    OpenItems = openItems ?? "",
                    CreatedAtLocal = Stamp(),
                    UpdatedAtLocal = Stamp(),
                    SourceIds = referenced
                };
                if (!SaveNotes()) return Fail("保存知识笔记失败，原文件保持不变。");
                noteId = id;

                string noteSourceId = "src_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                sources[noteSourceId] = new KnowledgeSource
                {
                    Id = noteSourceId,
                    WorkspaceId = workspaceId,
                    Kind = KindText(KnowledgeSourceKind.Note),
                    Path = "",
                    Label = cleanTitle,
                    GrantedAtLocal = Stamp(),
                    NoteId = id
                };
                if (!SaveSources()) return Fail("保存资料来源失败，原文件保持不变。");
                try { RefreshIndex(workspaceId); } catch { }
                return Ok("已保存知识笔记“" + cleanTitle + "”。");
            }
        }

        internal List<KnowledgeNote> ListNotes(string workspaceId)
        {
            return notes.Values
                .Where(n => n.WorkspaceId.Equals(workspaceId ?? "", StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n.CreatedAtLocal).ToList();
        }

        // 遗忘笔记：连同派生索引与引用一并清除，旧对话不得恢复。
        internal KnowledgeOperationResult ForgetNote(string workspaceId, string noteId)
        {
            using (MutexScope scope = Enter())
            {
                KnowledgeNote note;
                if (!notes.TryGetValue(noteId ?? "", out note)) return Fail("未找到该知识笔记。");
                if (!note.WorkspaceId.Equals(workspaceId ?? "", StringComparison.OrdinalIgnoreCase))
                    return Fail("该知识笔记不属于当前工作空间。");
                var derived = sources.Values
                    .Where(s => s.Kind.Equals(KindText(KnowledgeSourceKind.Note), StringComparison.OrdinalIgnoreCase)
                        && s.NoteId.Equals(noteId, StringComparison.OrdinalIgnoreCase))
                    .Select(s => s.Id).ToList();
                // 顺序：先清派生索引与引用授权，再删笔记正文，任一步失败都不会留下仍可检索的内容。
                foreach (string sid in derived) index.PurgeSource(sid);
                try { index.Save(); } catch { }
                foreach (string sid in derived)
                {
                    sources.Remove(sid);
                    lastResults.RemoveAll(r => r.SourceId.Equals(sid, StringComparison.OrdinalIgnoreCase));
                }
                if (!SaveSources()) return Fail("保存资料来源失败，原文件保持不变。");
                notes.Remove(noteId);
                if (!SaveNotes()) return Fail("保存知识笔记失败，原文件保持不变。");
                return Ok("已遗忘知识笔记“" + (note.Title ?? "") + "”，相关索引与候选已清除。");
            }
        }

        // ---------- 索引与检索 ----------

        internal KnowledgeIndexBuildResult RefreshIndex(string workspaceId)
        {
            using (MutexScope scope = Enter())
            {
                index.Load();
                var kept = index.Entries.Values
                    .Where(e => !e.WorkspaceId.Equals(workspaceId ?? "", StringComparison.OrdinalIgnoreCase)).ToList();
                var workspaceSources = ListSources(workspaceId);
                KnowledgeIndexBuildResult built = index.Build(workspaceId, workspaceSources, notes);
                kept.AddRange(built.Entries);
                index.Replace(kept);
                try
                {
                    index.Save();
                    built.IndexSaved = true;
                }
                catch (Exception ex)
                {
                    built.IndexSaved = false;
                    built.IndexError = ex.Message;
                }
                return built;
            }
        }

        internal List<KnowledgeSearchResult> Search(string workspaceId, string query, int maxResults)
        {
            string space = String.IsNullOrWhiteSpace(workspaceId) ? currentWorkspaceId : workspaceId;
            var results = new List<KnowledgeSearchResult>();
            if (String.IsNullOrWhiteSpace(space) || String.IsNullOrWhiteSpace(query)) return results;
            using (MutexScope scope = Enter())
            {
                index.Load();
                var granted = new HashSet<string>(
                    sources.Values.Where(s => s.WorkspaceId.Equals(space, StringComparison.OrdinalIgnoreCase)).Select(s => s.Id),
                    StringComparer.OrdinalIgnoreCase);
                var candidates = index.Entries.Values
                    .Where(e => e.WorkspaceId.Equals(space, StringComparison.OrdinalIgnoreCase) && granted.Contains(e.SourceId))
                    .ToList();
                results = KnowledgeIndex.Rank(candidates, query, maxResults <= 0 ? 5 : maxResults);
            }
            lastResults.Clear();
            lastResults.AddRange(results);
            return results;
        }

        // ---------- 落盘 ----------

        private bool SaveWorkspaces()
        {
            try { workspaceFile.Save(workspaces); return true; }
            catch { return false; }
        }

        private bool SaveSources()
        {
            try { sourceFile.Save(sources); return true; }
            catch { return false; }
        }

        private bool SaveNotes()
        {
            try { noteFile.Save(notes); return true; }
            catch { return false; }
        }

        private bool SaveCurrentWorkspace()
        {
            try
            {
                stateFile.Save(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "current", currentWorkspaceId ?? "" }
                });
                return true;
            }
            catch { return false; }
        }

        // ---------- 杂项 ----------

        private string Stamp() { return now().ToString("yyyy-MM-dd HH:mm:ss"); }

        internal static string KindText(KnowledgeSourceKind kind)
        {
            switch (kind)
            {
                case KnowledgeSourceKind.Folder: return "folder";
                case KnowledgeSourceKind.Document: return "document";
                default: return "note";
            }
        }

        private static KnowledgeOperationResult Fail(string message)
        {
            return new KnowledgeOperationResult { Success = false, Message = message };
        }

        private static KnowledgeOperationResult Ok(string message)
        {
            return new KnowledgeOperationResult { Success = true, Message = message };
        }

        private MutexScope Enter()
        {
            var gate = new Mutex(false, mutexName);
            try
            {
                if (!gate.WaitOne(2000)) { gate.Dispose(); throw new TimeoutException("另一条本地指令正在执行，请稍后重试。"); }
            }
            catch (AbandonedMutexException) { /* 已获得互斥量，释放责任仍在本次作用域 */ }
            return new MutexScope(gate);
        }

        private sealed class MutexScope : IDisposable
        {
            private Mutex gate;
            internal MutexScope(Mutex mutex) { gate = mutex; }
            public void Dispose()
            {
                if (gate == null) return;
                Mutex local = gate;
                gate = null;
                try { local.ReleaseMutex(); } catch { }
                try { local.Dispose(); } catch { }
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DesktopAssistant
{
    // 派生索引条目。索引可重建（§8.15），但同样按当前用户 DPAPI 加密保存，避免正文外泄。
    internal sealed class KnowledgeIndexEntry
    {
        public string Id { get; set; }
        public string SourceId { get; set; }
        public string WorkspaceId { get; set; }
        public string FileName { get; set; }
        public string Path { get; set; }
        public string Version { get; set; }
        public string ModifiedUtc { get; set; }
        public int LineStart { get; set; }
        public int LineEnd { get; set; }
        public string Text { get; set; }
    }

    internal sealed class KnowledgeIndexBuildResult
    {
        public int IndexedFiles { get; set; }
        public int IndexedChunks { get; set; }
        public List<string> FailedFiles { get; set; }
        public List<string> UnsupportedFiles { get; set; }
        public List<string> Truncated { get; set; }
        public List<KnowledgeIndexEntry> Entries { get; set; }
        public bool IndexSaved { get; set; }
        public string IndexError { get; set; }

        internal KnowledgeIndexBuildResult()
        {
            FailedFiles = new List<string>();
            UnsupportedFiles = new List<string>();
            Truncated = new List<string>();
            Entries = new List<KnowledgeIndexEntry>();
            IndexError = "";
        }
    }

    // 知识库本机索引：按授权资料构建段落索引，并做中英文混合的本地检索打分。
    internal sealed class KnowledgeIndex
    {
        internal const int MaxIndexBytes = 32 * 1024 * 1024;
        internal const int MaxFiles = 2000;
        internal const int MaxChunks = 20000;
        internal const int MaxFileBytes = 8 * 1024 * 1024;
        internal const int MaxFileChars = 200000;
        internal const int ChunkChars = 800;

        private readonly ProtectedJsonFile<KnowledgeIndexEntry> file;
        private readonly string path;
        private readonly Func<DateTime> now;
        private bool loaded;

        internal KnowledgeIndex(string root, Func<DateTime> clock)
        {
            path = Path.Combine(Path.GetFullPath(root), "knowledge_index.bin");
            file = new ProtectedJsonFile<KnowledgeIndexEntry>(root, "knowledge_index", MaxIndexBytes);
            now = clock ?? (() => DateTime.Now);
            Entries = new Dictionary<string, KnowledgeIndexEntry>(StringComparer.OrdinalIgnoreCase);
        }

        internal string IndexPath { get { return path; } }
        internal string CorruptedPath { get; private set; }
        internal bool Corrupted { get { return file.Corrupted || !String.IsNullOrEmpty(CorruptedPath); } }
        internal Dictionary<string, KnowledgeIndexEntry> Entries { get; private set; }

        internal void Load()
        {
            if (loaded) return;
            loaded = true;
            Entries = new Dictionary<string, KnowledgeIndexEntry>(StringComparer.OrdinalIgnoreCase);
            try
            {
                Entries = file.Read();
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                if (file.Corrupted) Quarantine();
            }
        }

        internal string LastError { get; private set; }

        internal void Save()
        {
            try { file.Save(Entries); }
            catch (InvalidDataException) { throw; }
        }

        internal void Replace(IEnumerable<KnowledgeIndexEntry> entries)
        {
            Entries = new Dictionary<string, KnowledgeIndexEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (KnowledgeIndexEntry entry in entries)
            {
                if (entry != null && !String.IsNullOrWhiteSpace(entry.Id)) Entries[entry.Id] = entry;
            }
        }

        internal void PurgeSource(string sourceId)
        {
            var keep = Entries.Values.Where(e => !e.SourceId.Equals(sourceId ?? "", StringComparison.OrdinalIgnoreCase)).ToList();
            Replace(keep);
        }

        // 索引损坏时保留原件并隔离，随后可重新构建。
        private void Quarantine()
        {
            string stamp = now().ToString("yyyyMMdd-HHmmss");
            string target = path + ".corrupt-" + stamp;
            try
            {
                File.Move(path, target);
                CorruptedPath = target;
            }
            catch { CorruptedPath = path; }
            try { file.Read(); } catch { }
        }

        // ---------- 构建 ----------

        internal KnowledgeIndexBuildResult Build(string workspaceId, IList<KnowledgeSource> sources,
            IDictionary<string, KnowledgeNote> notes)
        {
            var result = new KnowledgeIndexBuildResult();
            foreach (KnowledgeSource source in sources ?? new List<KnowledgeSource>())
            {
                if (source == null) continue;
                if (source.Kind == "note")
                {
                    KnowledgeNote note;
                    if (!notes.TryGetValue(source.NoteId ?? "", out note))
                    {
                        result.FailedFiles.Add(source.Label ?? source.Id);
                        continue;
                    }
                    AddChunks(result, source, note.Title ?? "", "", note.UpdatedAtLocal ?? "", note.UpdatedAtLocal ?? "",
                        JoinNote(note));
                    result.IndexedFiles++;
                    continue;
                }
                if (source.Kind == "folder")
                {
                    foreach (string file in EnumerateFiles(source.Path))
                    {
                        if (!IsSupported(file))
                        {
                            result.UnsupportedFiles.Add(Path.GetFileName(file));
                            continue;
                        }
                        if (ReadAndAdd(result, source, file)) result.IndexedFiles++;
                        else result.FailedFiles.Add(Path.GetFileName(file));
                    }
                    continue;
                }
                if (String.IsNullOrWhiteSpace(source.Path) || !File.Exists(source.Path))
                {
                    result.FailedFiles.Add(source.Label ?? source.Path);
                    continue;
                }
                if (!IsSupported(source.Path))
                {
                    result.UnsupportedFiles.Add(source.Label ?? Path.GetFileName(source.Path));
                    continue;
                }
                if (ReadAndAdd(result, source, source.Path)) result.IndexedFiles++;
                else result.FailedFiles.Add(source.Label ?? Path.GetFileName(source.Path));
            }
            return result;
        }

        private static string JoinNote(KnowledgeNote note)
        {
            var sb = new StringBuilder();
            if (!String.IsNullOrWhiteSpace(note.Title)) sb.AppendLine(note.Title);
            if (!String.IsNullOrWhiteSpace(note.Conclusion)) sb.AppendLine(note.Conclusion);
            if (!String.IsNullOrWhiteSpace(note.Body)) sb.AppendLine(note.Body);
            if (!String.IsNullOrWhiteSpace(note.Divergence)) sb.AppendLine(note.Divergence);
            if (!String.IsNullOrWhiteSpace(note.OpenItems)) sb.AppendLine(note.OpenItems);
            return sb.ToString();
        }

        private IEnumerable<string> EnumerateFiles(string root)
        {
            var found = new List<string>();
            if (String.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return found;
            var queue = new Queue<string>();
            var checkedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            queue.Enqueue(root);
            int visited = 0;
            while (queue.Count > 0 && visited < MaxFiles)
            {
                string folder = queue.Dequeue();
                string[] children;
                try { children = Directory.EnumerateFileSystemEntries(folder).ToArray(); }
                catch (UnauthorizedAccessException) { continue; }
                catch (IOException) { continue; }
                foreach (string child in children)
                {
                    if (visited >= MaxFiles) break;
                    visited++;
                    bool isDirectory;
                    try { isDirectory = Directory.Exists(child); }
                    catch { continue; }
                    if (isDirectory)
                    {
                        try { if (!AssistantPaths.IsProtected(child)) queue.Enqueue(child); }
                        catch { }
                        continue;
                    }
                    // 复用 F2 的范围校验：越界、链接、敏感路径一律不读。
                    if (ScopedFileSearch.InScope(root, child, checkedFolders)) found.Add(child);
                }
            }
            return found;
        }

        private bool ReadAndAdd(KnowledgeIndexBuildResult result, KnowledgeSource source, string file)
        {
            string text;
            try { text = ReadText(file); }
            catch { return false; }
            if (String.IsNullOrWhiteSpace(text)) return false;
            var info = new FileInfo(file);
            AddChunks(result, source, Path.GetFileName(file), file,
                info.LastWriteTime.ToString("yyyy-MM-dd HH:mm"), info.LastWriteTimeUtc.ToString("o"), text);
            return true;
        }

        internal static string ReadText(string file)
        {
            byte[] bytes = File.ReadAllBytes(file);
            if (bytes.Length > MaxFileBytes) bytes = new ArraySegment<byte>(bytes, 0, MaxFileBytes).ToArray();
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException)
            {
                try { text = Encoding.GetEncoding("GB18030").GetString(bytes); }
                catch { text = Encoding.UTF8.GetString(bytes); }
            }
            if (text.Length > MaxFileChars) text = text.Substring(0, MaxFileChars);
            return text;
        }

        internal static bool IsSupported(string file)
        {
            string ext = Path.GetExtension(file ?? "") ?? "";
            return ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".txt", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".text", StringComparison.OrdinalIgnoreCase);
        }

        private void AddChunks(KnowledgeIndexBuildResult result, KnowledgeSource source, string fileName, string filePath,
            string version, string modified, string text)
        {
            string[] lines = (text ?? "").Replace("\r\n", "\n").Split('\n');
            var sb = new StringBuilder();
            int start = 0;
            int seq = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                if (sb.Length > 0 && sb.Length + lines[i].Length > ChunkChars)
                {
                    AddEntry(result, source, fileName, filePath, version, modified, start + 1, i, sb.ToString(), seq++);
                    sb.Length = 0;
                    start = i;
                    if (result.Entries.Count >= MaxChunks)
                    {
                        result.Truncated.Add(fileName);
                        return;
                    }
                }
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(lines[i]);
            }
            if (sb.Length > 0) AddEntry(result, source, fileName, filePath, version, modified, start + 1, lines.Length, sb.ToString(), seq);
        }

        private void AddEntry(KnowledgeIndexBuildResult result, KnowledgeSource source, string fileName, string filePath,
            string version, string modified, int lineStart, int lineEnd, string text, int seq)
        {
            if (result.Entries.Count >= MaxChunks) return;
            var entry = new KnowledgeIndexEntry
            {
                Id = source.Id + "#" + seq.ToString(),
                SourceId = source.Id,
                WorkspaceId = source.WorkspaceId,
                FileName = fileName,
                Path = filePath,
                Version = version,
                ModifiedUtc = modified,
                LineStart = lineStart,
                LineEnd = lineEnd,
                Text = text
            };
            result.Entries.Add(entry);
            result.IndexedChunks++;
        }

        // ---------- 检索 ----------

        internal static List<KnowledgeSearchResult> Rank(List<KnowledgeIndexEntry> entries, string query, int maxResults)
        {
            var results = new List<KnowledgeSearchResult>();
            List<string> terms = Tokenize(query);
            if (terms.Count == 0 || entries == null) return results;
            foreach (KnowledgeIndexEntry entry in entries)
            {
                if (entry == null || String.IsNullOrEmpty(entry.Text)) continue;
                string lower = entry.Text.ToLowerInvariant();
                string name = (entry.FileName ?? "").ToLowerInvariant();
                double score = 0;
                int hits = 0;
                foreach (string term in terms)
                {
                    int count = CountOccurrences(lower, term);
                    if (count > 0)
                    {
                        hits++;
                        score += count * (1.0 + (term.Length - 1) * 0.4);
                    }
                    if (name.Length > 0 && name.Contains(term)) score += 1.5;
                }
                if (hits == 0) continue;
                score /= terms.Count;
                results.Add(new KnowledgeSearchResult
                {
                    SourceId = entry.SourceId,
                    WorkspaceId = entry.WorkspaceId,
                    FileName = entry.FileName,
                    Path = entry.Path,
                    Version = entry.Version,
                    LineStart = entry.LineStart,
                    LineEnd = entry.LineEnd,
                    Snippet = Snippet(entry.Text, terms),
                    Score = score
                });
            }
            results.Sort((a, b) => b.Score.CompareTo(a.Score));
            int limit = maxResults <= 0 ? 5 : maxResults;
            return results.Take(limit).ToList();
        }

        // 中文按二元组、拉丁按词切分，纯本机匹配，不发起任何外部检索。
        internal static List<string> Tokenize(string query)
        {
            var terms = new List<string>();
            string q = (query ?? "").Trim().ToLowerInvariant();
            if (q.Length == 0) return terms;
            foreach (Match match in Regex.Matches(q, @"[\p{L}\p{N}_-]+"))
            {
                string word = match.Value;
                int i = 0;
                while (i < word.Length)
                {
                    bool cjk = IsCjk(word[i]);
                    int j = i;
                    while (j < word.Length && IsCjk(word[j]) == cjk) j++;
                    string segment = word.Substring(i, j - i);
                    if (cjk)
                    {
                        if (segment.Length == 1) terms.Add(segment);
                        else for (int k = 0; k + 1 < segment.Length; k++) terms.Add(segment.Substring(k, 2));
                    }
                    else if (segment.Length >= 2) terms.Add(segment);
                    i = j;
                }
            }
            return terms.Distinct().ToList();
        }

        private static bool IsCjk(char c)
        {
            return (c >= '一' && c <= '鿿') || (c >= '㐀' && c <= '䶿') || (c >= '豈' && c <= '﫿');
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            if (String.IsNullOrEmpty(haystack) || String.IsNullOrEmpty(needle)) return 0;
            int count = 0;
            int at = 0;
            while ((at = haystack.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
            {
                count++;
                at += needle.Length;
                if (count >= 64) break;
            }
            return count;
        }

        private static string Snippet(string text, List<string> terms)
        {
            if (String.IsNullOrEmpty(text)) return "";
            string lower = text.ToLowerInvariant();
            int at = -1;
            foreach (string term in terms)
            {
                int position = lower.IndexOf(term, StringComparison.Ordinal);
                if (position >= 0 && (at < 0 || position < at)) at = position;
            }
            if (at < 0) at = 0;
            int from = Math.Max(0, at - 60);
            int length = Math.Min(text.Length - from, 200);
            string snippet = text.Substring(from, length).Replace("\r", " ").Replace("\n", " ").Trim();
            return (from > 0 ? "…" : "") + snippet + (from + length < text.Length ? "…" : "");
        }
    }
}

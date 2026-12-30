using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DesktopAssistant
{
    // §8.11 知识库 / §8.14 工作空间 / §8.15 存储的隔离测试。
    // 覆盖：工作空间隔离、资料来源授权、删除与遗忘、损坏文件保留。
    internal static class KnowledgeStoreTests
    {
        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception(msg);
        }

        private static string TempDir(string tag)
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopAssistant_Tests_" + tag + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        internal static void T37_KnowledgeBaseWorkspaceIsolationGrantsAndForget()
        {
            string data = TempDir("kb_data");
            string docs = TempDir("kb_docs");
            try
            {
                Directory.CreateDirectory(Path.Combine(docs, "sub"));
                File.WriteAllText(Path.Combine(docs, "alpha.md"), "# 甲项目\n部署说明：服务端口 8080\n负责人 张三\n", Encoding.UTF8);
                File.WriteAllText(Path.Combine(docs, "beta.md"), "# 乙项目\n预算说明：年度预算 12 万\n", Encoding.UTF8);
                File.WriteAllText(Path.Combine(docs, "other.md"), "# 丙项目\n独此一份的资料记录\n", Encoding.UTF8);
                File.WriteAllText(Path.Combine(docs, "sub", "deep.txt"), "深层文档：部署回滚步骤\n", Encoding.UTF8);
                File.WriteAllText(Path.Combine(docs, "skip.bin"), "二进制不支持\n", Encoding.UTF8);

                DateTime clock = new DateTime(2026, 12, 30, 10, 0, 0);
                KnowledgeStore store = new KnowledgeStore(data, delegate { return clock; });
                store.Load();

                // ---------- 1. 工作空间隔离 ----------
                string wsA, wsB, wsC;
                Assert(store.CreateWorkspace("项目甲", out wsA).Success, "应创建工作空间甲");
                Assert(store.CreateWorkspace("项目乙", out wsB).Success, "应创建工作空间乙");
                Assert(store.CreateWorkspace("项目丙", out wsC).Success, "应创建工作空间丙");
                Assert(store.ListWorkspaces().Count == 3, "应列出三个工作空间");

                // ---------- 2. 资料来源授权 ----------
                string missingId;
                Assert(!store.GrantSource(wsA, Path.Combine(docs, "not-exist.md"), KnowledgeSourceKind.Document, out missingId).Success,
                    "不存在的文档不得授权");
                string badId;
                Assert(!store.GrantSource(wsA, "not-a-path", KnowledgeSourceKind.Folder, out badId).Success,
                    "非法目录不得授权");

                string folderSourceId, docSourceId;
                KnowledgeOperationResult grantA = store.GrantSource(wsA, docs, KnowledgeSourceKind.Folder, out folderSourceId);
                Assert(grantA.Success && folderSourceId != "", "目录授权应成功：" + grantA.Message);
                KnowledgeOperationResult grantB = store.GrantSource(wsB, Path.Combine(docs, "beta.md"), KnowledgeSourceKind.Document, out docSourceId);
                Assert(grantB.Success && docSourceId != "", "单份文档授权应成功：" + grantB.Message);
                Assert(store.ListSources(wsA).Count == 1 && store.ListSources(wsB).Count == 1, "各工作空间的资料来源应相互独立");
                string dupId;
                Assert(!store.GrantSource(wsA, docs, KnowledgeSourceKind.Folder, out dupId).Success, "重复授权应被拒绝");

                // ---------- 3. 检索范围 = 当前工作空间已授权的资料 ----------
                List<KnowledgeSearchResult> inA = store.Search(wsA, "部署", 5);
                Assert(inA.Count > 0, "目录授权后应能检索到授权目录内的段落");
                Assert(inA.Exists(r => r.Path.EndsWith("deep.txt", StringComparison.OrdinalIgnoreCase)),
                    "目录授权应递归包含子目录文档");
                Assert(inA.Exists(r => r.Version != null && r.Version.Length > 0), "检索结果应带文件版本时间");
                Assert(inA.Exists(r => r.LineStart > 0), "检索结果应能定位到行号");
                Assert(!inA.Exists(r => r.FileName == "skip.bin"), "不支持的格式不得进入索引");

                List<KnowledgeSearchResult> inB = store.Search(wsB, "部署", 5);
                Assert(inB.Count == 0, "未授权的资料不得跨工作空间被检索到");
                Assert(store.Search(wsB, "预算", 5).Count > 0, "单份文档授权后应能检索该文档");
                Assert(store.Search(wsC, "部署", 5).Count == 0, "没有授权的工作空间不得检索到任何资料");
                Assert(store.Search(wsB, "独此一份", 5).Count == 0, "未授权文件不得被间接读到");

                // ---------- 4. 知识笔记按工作空间隔离 ----------
                string noteId;
                KnowledgeOperationResult note = store.SaveNote(wsA, "甲项目调研", "结论：端口 8080 保持不变",
                    "正文：本期不动端口，下期再评估。", "分歧：暂无", "待查：回滚时间", new List<string> { folderSourceId }, out noteId);
                Assert(note.Success && noteId != "", "应保存知识笔记：" + note.Message);
                Assert(store.ListNotes(wsA).Count == 1 && store.ListNotes(wsB).Count == 0, "笔记不得跨工作空间出现");
                Assert(store.Search(wsA, "保持不变", 5).Count > 0, "笔记内容应可检索");
                Assert(store.Search(wsB, "保持不变", 5).Count == 0, "笔记不得跨工作空间被检索");

                // 切换工作空间应清除旧检索结果
                Assert(store.Search(wsA, "部署", 5).Count > 0, "切换前应有检索结果");
                Assert(store.SwitchWorkspace(wsB).Success, "应能切换工作空间");
                Assert(store.LastResults.Count == 0, "切换工作空间必须清除旧检索结果");
                Assert(store.CurrentWorkspaceId == wsB, "当前工作空间应已切换");

                // ---------- 5. 遗忘与撤销 ----------
                KnowledgeOperationResult forget = store.ForgetNote(wsA, noteId);
                Assert(forget.Success, "应能遗忘知识笔记：" + forget.Message);
                Assert(store.ListNotes(wsA).Count == 0, "遗忘后笔记应消失");
                Assert(store.Search(wsA, "保持不变", 5).Count == 0, "遗忘后不得再检索到笔记内容");

                KnowledgeOperationResult revoke = store.RevokeSource(wsA, folderSourceId);
                Assert(revoke.Success, "应能撤销目录授权：" + revoke.Message);
                Assert(store.Search(wsA, "部署", 5).Count == 0, "撤销后不得再检索到该目录内容");
                Assert(File.Exists(Path.Combine(docs, "alpha.md")), "撤销授权绝不能删除源文件");
                Assert(store.ListSources(wsA).Count == 0, "撤销后资料来源列表应为空");

                // 重新授权后索引应重建
                string againId;
                Assert(store.GrantSource(wsA, docs, KnowledgeSourceKind.Folder, out againId).Success, "应能重新授权目录");
                Assert(store.Search(wsA, "部署", 5).Count > 0, "重新授权后索引应重建并可检索");

                // ---------- 6. 持久化：遗忘与撤销不可被恢复 ----------
                KnowledgeStore reopened = new KnowledgeStore(data, delegate { return clock; });
                KnowledgeLoadResult reopenedLoad = reopened.Load();
                Assert(!reopenedLoad.LoadedWithCorruption, "正常库不应报损坏");
                Assert(reopened.ListWorkspaces().Count == 3, "工作空间应持久化");
                Assert(reopened.ListNotes(wsA).Count == 0, "被遗忘的笔记不得在重启后复活");
                Assert(reopened.ListSources(wsA).Count == 1, "重新授权的资料来源应持久化");
                Assert(reopened.ListSources(wsB).Count == 1, "其他工作空间的授权不得串到当前库");

                // ---------- 7. 本地优先：正文与索引都不得明文落盘 ----------
                string notesPath = Path.Combine(data, "knowledge_notes.bin");
                string indexPath = Path.Combine(data, "knowledge_index.bin");
                Assert(File.Exists(notesPath) && File.Exists(indexPath), "笔记与索引应分别落盘");
                string notesRaw = Encoding.UTF8.GetString(File.ReadAllBytes(notesPath));
                Assert(!notesRaw.Contains("保持不变"), "笔记正文不得以明文落盘");
                string indexRaw = Encoding.UTF8.GetString(File.ReadAllBytes(indexPath));
                Assert(!indexRaw.Contains("8080") && !indexRaw.Contains("部署"), "索引正文不得以明文落盘");

                // ---------- 8. 索引可重建 ----------
                File.Delete(indexPath);
                KnowledgeStore withoutIndex = new KnowledgeStore(data, delegate { return clock; });
                withoutIndex.Load();
                Assert(withoutIndex.Search(wsA, "部署", 5).Count == 0, "索引文件缺失时不应有检索结果");
                withoutIndex.RefreshIndex(wsA);
                Assert(withoutIndex.Search(wsA, "部署", 5).Count > 0, "索引应可重建");

                // ---------- 9. 损坏文件保留 ----------
                byte[] garbage = new byte[] { 9, 8, 7, 6, 5, 4, 3, 2 };
                File.WriteAllBytes(notesPath, garbage);
                KnowledgeStore broken = new KnowledgeStore(data, delegate { return clock; });
                KnowledgeLoadResult brokenLoad = broken.Load();
                Assert(brokenLoad.LoadedWithCorruption, "损坏文件应被标记");
                Assert(brokenLoad.CorruptedFiles.Exists(p => p == notesPath), "应列出损坏文件路径");
                Assert(File.ReadAllBytes(notesPath).SequenceEqual(garbage), "损坏原文件必须原样保留，不得覆盖");
                Assert(broken.ListWorkspaces().Count == 3, "单个文件损坏不得影响其他存储");
                Assert(broken.ListSources(wsB).Count == 1, "单个文件损坏不得影响资料来源读取");

                string brokenNoteId;
                Assert(!broken.SaveNote(wsB, "损坏后写入", "结论", "正文", "", "", new List<string>(), out brokenNoteId).Success,
                    "损坏文件保留期间不得覆盖写入");
                Assert(File.ReadAllBytes(notesPath).SequenceEqual(garbage), "写入被拒后损坏原文件仍须保持不变");

                // ---------- 10. 原子写入不留临时文件 ----------
                Assert(!Directory.GetFiles(data).Any(f => f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)),
                    "原子写入不应残留临时文件");
            }
            finally
            {
                TryDeleteDir(data);
                TryDeleteDir(docs);
            }
        }
    }
}

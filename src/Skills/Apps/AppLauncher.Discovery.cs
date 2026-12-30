using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Xml.Linq;
using Microsoft.Win32;

namespace DesktopAssistant
{
    public sealed partial class AppLauncher
    {
        public List<WhitelistAppEntry> DiscoverWhitelist()
        {
            Dictionary<string, WhitelistAppEntry> map =
                new Dictionary<string, WhitelistAppEntry>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> seenNormTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            map[ComputerKey] = new WhitelistAppEntry
            {
                Key = ComputerKey,
                Title = "此电脑",
                Path = "shell:MyComputerFolder",
                Source = "shell"
            };
            map[BinKey] = new WhitelistAppEntry
            {
                Key = BinKey,
                Title = "回收站",
                Path = "shell:RecycleBinFolder",
                Source = "shell"
            };

            // 源 1：个人桌面与公用桌面 .lnk（保留原 Catalog.cs 优先级与（公用）规则）
            List<string> desktopFolders = new List<string>();
            if (!String.IsNullOrWhiteSpace(personalDesktopDir)) desktopFolders.Add(personalDesktopDir);
            if (!String.IsNullOrWhiteSpace(commonDesktopDir) &&
                !String.Equals(personalDesktopDir, commonDesktopDir, StringComparison.OrdinalIgnoreCase))
            {
                desktopFolders.Add(commonDesktopDir);
            }

            foreach (string folder in desktopFolders)
            {
                if (!Directory.Exists(folder)) continue;
                FileInfo[] files;
                try { files = new DirectoryInfo(folder).GetFiles(); }
                catch { continue; }

                foreach (FileInfo file in files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (!file.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                        (file.Attributes & FileAttributes.Hidden) != 0)
                    {
                        continue;
                    }

                    string name = Path.GetFileNameWithoutExtension(file.Name);
                    string title;
                    if (!CatalogLabels.TryGetValue(name, out title)) title = name;
                    bool duplicate = map.ContainsKey(name);
                    bool isPersonal = String.Equals(folder, personalDesktopDir, StringComparison.OrdinalIgnoreCase);
                    string key = isPersonal ? name : PublicPrefix + name;

                    if (!map.ContainsKey(key))
                    {
                        map[key] = new WhitelistAppEntry
                        {
                            Key = key,
                            Path = file.FullName,
                            Title = title + (duplicate ? "（公用）" : ""),
                            Source = isPersonal ? "desktop" : "public_desktop"
                        };
                        seenNormTitles.Add(Normalize(title));
                        seenNormTitles.Add(Normalize(name));
                    }
                }
            }

            // 源 2：开始菜单程序目录（用户 + 公用递归 .lnk，桌面隐藏或删除快捷方式时仍可发现）
            foreach (string smDir in startMenuDirs)
            {
                ScanStartMenuRecursive(smDir, 0, map, seenNormTitles);
            }

            // 源 3：Windows 注册表 App Paths（HKCU 优先于 HKLM，仅接受通过安全门禁的本地 .exe）
            if (includeRegistryAppPaths)
            {
                ScanRegistryAppPaths(map, seenNormTitles);
            }

            // 源 4：本地已核验应用路径缓存（verified_apps.json）
            if (!String.IsNullOrWhiteSpace(verifiedCachePath))
            {
                ScanVerifiedAppCache(map, seenNormTitles);
            }

            // 只读解析 DesktopDrawer\layout.xml 继承分类与排序，绝不写回
            List<string> layoutOrder = new List<string>();
            Dictionary<string, string> keyToCategory = LoadDrawerLayoutReadOnly(layoutOrder);
            foreach (KeyValuePair<string, string> kv in keyToCategory)
            {
                WhitelistAppEntry entry;
                if (map.TryGetValue(kv.Key, out entry))
                {
                    entry.CategoryId = kv.Value;
                }
            }

            Dictionary<string, List<string>> aliases = LoadAliases();
            foreach (WhitelistAppEntry entry in map.Values)
            {
                string rawKey = StripSourcePrefix(entry.Key);
                List<string> aliasList;
                if (aliases.TryGetValue(entry.Key, out aliasList) ||
                    aliases.TryGetValue(rawKey, out aliasList) ||
                    aliases.TryGetValue(entry.Title, out aliasList))
                {
                    entry.Aliases = new List<string>(aliasList);
                }
                entry.AppCategory = AppCategoryClassifier.Classify(entry);
            }

            List<WhitelistAppEntry> ordered = new List<WhitelistAppEntry>();
            HashSet<string> added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in layoutOrder)
            {
                WhitelistAppEntry entry;
                if (map.TryGetValue(key, out entry) && added.Add(entry.Key))
                    ordered.Add(entry);
            }
            foreach (WhitelistAppEntry entry in map.Values.OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase))
            {
                if (added.Add(entry.Key))
                    ordered.Add(entry);
            }
            return ordered;
        }

        private void ScanStartMenuRecursive(string dir, int depth, Dictionary<string, WhitelistAppEntry> map, HashSet<string> seenNormTitles)
        {
            if (depth > 4 || String.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            try
            {
                FileAttributes dirAttr = File.GetAttributes(dir);
                if ((dirAttr & FileAttributes.ReparsePoint) != 0) return;
                if (depth > 0 && (dirAttr & FileAttributes.Hidden) != 0) return;
            }
            catch { return; }

            DirectoryInfo di = new DirectoryInfo(dir);
            FileInfo[] files;
            try { files = di.GetFiles("*.lnk"); }
            catch { files = new FileInfo[0]; }

            foreach (FileInfo file in files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                if ((file.Attributes & FileAttributes.Hidden) != 0) continue;
                string name = Path.GetFileNameWithoutExtension(file.Name);
                if (String.IsNullOrWhiteSpace(name)) continue;
                if (AssistantPaths.RestrictedName(name) || AuxiliaryShortcutNameRegex.IsMatch(name)) continue;

                string title;
                if (!CatalogLabels.TryGetValue(name, out title)) title = name;
                string normTitle = Normalize(title);
                string normName = Normalize(name);
                if (seenNormTitles.Contains(normTitle) || seenNormTitles.Contains(normName))
                    continue;

                string key = StartMenuPrefix + name;
                if (!map.ContainsKey(key))
                {
                    map[key] = new WhitelistAppEntry
                    {
                        Key = key,
                        Title = title,
                        Path = file.FullName,
                        Source = "start_menu"
                    };
                    seenNormTitles.Add(normTitle);
                    seenNormTitles.Add(normName);
                }
            }

            DirectoryInfo[] subDirs;
            try { subDirs = di.GetDirectories(); }
            catch { return; }
            for (int i = 0; i < subDirs.Length; i++)
            {
                ScanStartMenuRecursive(subDirs[i].FullName, depth + 1, map, seenNormTitles);
            }
        }

        private void ScanRegistryAppPaths(Dictionary<string, WhitelistAppEntry> map, HashSet<string> seenNormTitles)
        {
            IEnumerable<KeyValuePair<string, string>> entries = registryAppPathsProvider != null
                ? registryAppPathsProvider()
                : EnumerateWindowsRegistryAppPaths();
            if (entries == null) return;

            foreach (KeyValuePair<string, string> kv in entries)
            {
                string rawSubKey = (kv.Key ?? "").Trim();
                string exePath = NormalizeRegistryExePath(kv.Value);
                if (String.IsNullOrEmpty(exePath)) continue;

                string err;
                if (!WhitelistAppEntry.IsSafeExecutableTarget(exePath, "", out err))
                    continue;

                string baseName = Path.GetFileNameWithoutExtension(exePath);
                if (String.IsNullOrWhiteSpace(baseName))
                    baseName = Path.GetFileNameWithoutExtension(rawSubKey);
                if (String.IsNullOrWhiteSpace(baseName) || AssistantPaths.RestrictedName(baseName))
                    continue;

                string canonicalKey;
                if (!FriendlyExeNames.TryGetValue(baseName, out canonicalKey))
                    canonicalKey = baseName;

                string title;
                if (!CatalogLabels.TryGetValue(canonicalKey, out title))
                    title = canonicalKey;

                string normTitle = Normalize(title);
                string normCanon = Normalize(canonicalKey);
                string normBase = Normalize(baseName);
                if (seenNormTitles.Contains(normTitle) || seenNormTitles.Contains(normCanon))
                    continue;

                string key = AppPathPrefix + canonicalKey;
                if (!map.ContainsKey(key))
                {
                    map[key] = new WhitelistAppEntry
                    {
                        Key = key,
                        Title = title,
                        Path = exePath,
                        Source = "app_paths",
                        TrustedExecutableSource = true
                    };
                    seenNormTitles.Add(normTitle);
                    seenNormTitles.Add(normCanon);
                    seenNormTitles.Add(normBase);
                }
            }
        }

        private static IEnumerable<KeyValuePair<string, string>> EnumerateWindowsRegistryAppPaths()
        {
            const string regSubPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
            List<KeyValuePair<string, string>> items = new List<KeyValuePair<string, string>>();
            RegistryKey[] roots = new[] { Registry.CurrentUser, Registry.LocalMachine };

            for (int r = 0; r < roots.Length; r++)
            {
                try
                {
                    using (RegistryKey appPaths = roots[r].OpenSubKey(regSubPath, false))
                    {
                        if (appPaths == null) continue;
                        string[] subNames = appPaths.GetSubKeyNames();
                        for (int i = 0; i < subNames.Length; i++)
                        {
                            try
                            {
                                using (RegistryKey sub = appPaths.OpenSubKey(subNames[i], false))
                                {
                                    if (sub == null) continue;
                                    object defVal = sub.GetValue("");
                                    string rawPath = defVal != null ? Convert.ToString(defVal) : "";
                                    if (!String.IsNullOrWhiteSpace(rawPath))
                                        items.Add(new KeyValuePair<string, string>(subNames[i], rawPath));
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }
            return items;
        }

        private static string NormalizeRegistryExePath(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return "";
            string s = Environment.ExpandEnvironmentVariables(raw.Trim());
            if (s.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = s.IndexOf('"', 1);
                if (end > 1) s = s.Substring(1, end - 1);
                else s = s.Trim('"');
            }
            s = s.Trim();
            // Windows 11 MSIX 应用在 App Paths 中常指向受保护的 WindowsApps 包内二进制，
            // 直接 CreateProcess 会缺少包上下文；若存在对应的 System32 标准存根（如 notepad.exe/mspaint.exe），优先映射之。
            if (s.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string fileName = Path.GetFileName(s);
                if (!String.IsNullOrWhiteSpace(fileName))
                {
                    string sysStub = Path.Combine(Environment.SystemDirectory, fileName);
                    if (File.Exists(sysStub) && !AssistantPaths.IsProtected(sysStub))
                        return sysStub;
                }
            }
            return s;
        }

        private void ScanVerifiedAppCache(Dictionary<string, WhitelistAppEntry> map, HashSet<string> seenNormTitles)
        {
            if (String.IsNullOrWhiteSpace(verifiedCachePath) || !File.Exists(verifiedCachePath)) return;
            try
            {
                if (AssistantPaths.IsProtected(verifiedCachePath)) return;
                FileInfo fi = new FileInfo(verifiedCachePath);
                if (fi.Length == 0 || fi.Length > 512 * 1024) return;

                string raw = File.ReadAllText(verifiedCachePath, Encoding.UTF8);
                JavaScriptSerializer js = new JavaScriptSerializer();
                List<VerifiedAppCacheItem> items = js.Deserialize<List<VerifiedAppCacheItem>>(raw);
                if (items == null) return;

                for (int i = 0; i < items.Count; i++)
                {
                    VerifiedAppCacheItem it = items[i];
                    if (it == null || String.IsNullOrWhiteSpace(it.ExePath)) continue;
                    string err;
                    if (!WhitelistAppEntry.IsSafeExecutableTarget(it.ExePath, "", out err))
                        continue;

                    string title = String.IsNullOrWhiteSpace(it.Title)
                        ? Path.GetFileNameWithoutExtension(it.ExePath)
                        : it.Title.Trim();
                    string rawKey = String.IsNullOrWhiteSpace(it.Key) ? title : StripSourcePrefix(it.Key);
                    if (AssistantPaths.RestrictedName(title) || AssistantPaths.RestrictedName(rawKey))
                        continue;

                    string normTitle = Normalize(title);
                    string normKey = Normalize(rawKey);
                    if (seenNormTitles.Contains(normTitle) || seenNormTitles.Contains(normKey))
                        continue;

                    string key = VerifiedCachePrefix + rawKey;
                    if (!map.ContainsKey(key))
                    {
                        map[key] = new WhitelistAppEntry
                        {
                            Key = key,
                            Title = title,
                            Path = it.ExePath,
                            Source = "verified_cache",
                            TrustedExecutableSource = true
                        };
                        seenNormTitles.Add(normTitle);
                        seenNormTitles.Add(normKey);
                    }
                }
            }
            catch
            {
                // 缓存损坏时静默忽略，不覆盖坏文件
            }
        }

        public bool RecordVerifiedAppPath(string key, string title, string exePath)
        {
            if (String.IsNullOrWhiteSpace(verifiedCachePath) || String.IsNullOrWhiteSpace(exePath))
                return false;
            string err;
            if (!WhitelistAppEntry.IsSafeExecutableTarget(exePath, "", out err))
                return false;
            string cleanKey = StripSourcePrefix(String.IsNullOrWhiteSpace(key) ? title : key);
            string cleanTitle = String.IsNullOrWhiteSpace(title) ? cleanKey : title.Trim();
            if (String.IsNullOrWhiteSpace(cleanKey) || AssistantPaths.RestrictedName(cleanKey) || AssistantPaths.RestrictedName(cleanTitle))
                return false;

            try
            {
                AssistantPaths.RequireWritable(verifiedCachePath);
                JavaScriptSerializer js = new JavaScriptSerializer();
                List<VerifiedAppCacheItem> items = new List<VerifiedAppCacheItem>();
                if (File.Exists(verifiedCachePath))
                {
                    string raw = File.ReadAllText(verifiedCachePath, Encoding.UTF8);
                    List<VerifiedAppCacheItem> existing = js.Deserialize<List<VerifiedAppCacheItem>>(raw);
                    if (existing != null) items = existing;
                }

                bool updated = false;
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i] != null &&
                        (String.Equals(Normalize(items[i].Title), Normalize(cleanTitle), StringComparison.OrdinalIgnoreCase) ||
                         String.Equals(Normalize(items[i].Key), Normalize(cleanKey), StringComparison.OrdinalIgnoreCase)))
                    {
                        items[i].Key = cleanKey;
                        items[i].Title = cleanTitle;
                        items[i].ExePath = exePath;
                        items[i].VerifiedAtUtc = DateTime.UtcNow.ToString("o");
                        updated = true;
                        break;
                    }
                }
                if (!updated)
                {
                    items.Add(new VerifiedAppCacheItem
                    {
                        Key = cleanKey,
                        Title = cleanTitle,
                        ExePath = exePath,
                        VerifiedAtUtc = DateTime.UtcNow.ToString("o")
                    });
                }

                SettingsStore.WriteAllTextAtomic(verifiedCachePath, SettingsStore.FormatJson(js.Serialize(items)));
                return true;
            }
            catch
            {
                return false;
            }
        }

    }
}

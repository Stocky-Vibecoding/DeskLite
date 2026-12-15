using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using DeskLite.Contracts;

namespace DeskLite
{
    public class LoadedModuleRecord
    {
        public ModuleManifest Manifest;
        public string ModuleDir;
        public string UiHtmlContent;
        public IDeskLiteModule Instance;
        public bool IsLoaded;
        public string LoadError;
    }

    public class ModuleManager : IModuleHost, IDisposable
    {
        public const string CORE_VERSION = "2.2.3";
        public const string DEFAULT_PUBLIC_REGISTRY = "https://raw.githubusercontent.com/Stocky-Vibecoding/DeskLite/main/registry.json";

        private readonly object _lock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        private readonly AppSettings _settings;
        private readonly SystemStatsProvider _stats;
        private readonly Form _uiHost;

        private readonly List<LoadedModuleRecord> _modules = new List<LoadedModuleRecord>();
        private readonly List<ModuleSourceConfig> _sources = new List<ModuleSourceConfig>();
        private readonly List<CatalogModuleEntry> _catalog = new List<CatalogModuleEntry>();
        private readonly Dictionary<string, Action> _sharedActions = new Dictionary<string, Action>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Func<object>> _sharedData = new Dictionary<string, Func<object>>(StringComparer.OrdinalIgnoreCase);

        private volatile bool _isRefreshingCatalog;
        private volatile bool _isInstalling;
        private volatile string _installStatus = "";
        private volatile string _catalogError = "";
        private volatile bool _restartRequired;

        public event Action ModulesChanged;
        public event Action<string, object> ModuleStatePushed;
        public event Action<string, string, object> ModuleEventPushed;
        public event Action<string> ToastRequested;
        public event Action FullStateRequested;
        public event Action TrayRefreshRequested;
        public event Action<string> OpenTabRequested;
        public event Action RestartAppRequested;

        public string CoreVersion { get { return CORE_VERSION; } }
        public string DataDir { get { return AppSettings.DataDir; } }
        public AppSettings Settings { get { return _settings; } }
        public SystemStatsProvider Stats { get { return _stats; } }
        public Form HostForm { get { return _uiHost; } }
        public string ModulesRootDir { get { return Path.Combine(AppSettings.DataDir, "modules"); } }
        public string SourcesPath { get { return Path.Combine(AppSettings.DataDir, "sources.json"); } }

        public bool IsRefreshingCatalog { get { return _isRefreshingCatalog; } }
        public bool IsInstalling { get { return _isInstalling; } }
        public string InstallStatus { get { return _installStatus; } }
        public string CatalogError { get { return _catalogError; } }
        public bool RestartRequired { get { return _restartRequired; } }

        public ModuleManager(AppSettings settings, SystemStatsProvider stats, Form uiHost)
        {
            _settings = settings;
            _stats = stats;
            _uiHost = uiHost;
            try
            {
                ServicePointManager.SecurityProtocol =
                    SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            }
            catch { }

            Directory.CreateDirectory(ModulesRootDir);
            LoadSources();
            AppDomain.CurrentDomain.AssemblyResolve += OnModuleAssemblyResolve;
        }

        private Assembly OnModuleAssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                string simpleName = new AssemblyName(args.Name).Name;
                if (string.Equals(simpleName, "DeskLite", StringComparison.OrdinalIgnoreCase))
                    return Assembly.GetExecutingAssembly();

                lock (_lock)
                {
                    foreach (var m in _modules)
                    {
                        string candidate = Path.Combine(m.ModuleDir, simpleName + ".dll");
                        if (File.Exists(candidate))
                            return Assembly.LoadFrom(candidate);
                    }
                }
            }
            catch { }
            return null;
        }

        public string GetModuleDir(string moduleId)
        {
            string d = Path.Combine(ModulesRootDir, SanitizeId(moduleId));
            Directory.CreateDirectory(d);
            return d;
        }

        private static string SanitizeId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "unknown";
            var sb = new StringBuilder();
            foreach (char c in id.Trim())
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.') sb.Append(c);
            }
            return sb.Length > 0 ? sb.ToString() : "unknown";
        }

        // ==================== SOURCES MANAGEMENT ====================

        private void LoadSources()
        {
            lock (_lock)
            {
                _sources.Clear();
                if (File.Exists(SourcesPath))
                {
                    try
                    {
                        string raw = File.ReadAllText(SourcesPath, Encoding.UTF8);
                        var root = _json.Deserialize<Dictionary<string, object>>(raw);
                        if (root != null && root.ContainsKey("sources") && root["sources"] is System.Collections.IEnumerable)
                        {
                            foreach (var item in (System.Collections.IEnumerable)root["sources"])
                            {
                                var d = item as Dictionary<string, object>;
                                if (d == null) continue;
                                var src = new ModuleSourceConfig
                                {
                                    Id = GetStr(d, "id", ""),
                                    Name = GetStr(d, "name", "Источник"),
                                    RegistryUrl = GetStr(d, "registryUrl", ""),
                                    Token = GetStr(d, "token", ""),
                                    Enabled = GetBool(d, "enabled", true),
                                    IsDefault = GetBool(d, "isDefault", false)
                                };
                                if (!string.IsNullOrWhiteSpace(src.RegistryUrl))
                                {
                                    if (string.IsNullOrWhiteSpace(src.Id))
                                        src.Id = "src_" + Math.Abs(src.RegistryUrl.GetHashCode()).ToString("x");
                                    _sources.Add(src);
                                }
                            }
                        }
                    }
                    catch { }
                }

                bool hasOfficial = false;
                foreach (var s in _sources)
                    if (string.Equals(s.Id, "official", StringComparison.OrdinalIgnoreCase)) { hasOfficial = true; break; }

                if (!hasOfficial)
                {
                    _sources.Insert(0, new ModuleSourceConfig
                    {
                        Id = "official",
                        Name = "DeskLite Official (GitHub)",
                        RegistryUrl = DEFAULT_PUBLIC_REGISTRY,
                        Token = "",
                        Enabled = true,
                        IsDefault = true
                    });
                    SaveSourcesUnlocked();
                }
            }
        }

        private void SaveSourcesUnlocked()
        {
            try
            {
                var list = new List<object>();
                foreach (var s in _sources)
                {
                    list.Add(new Dictionary<string, object>
                    {
                        { "id", s.Id },
                        { "name", s.Name },
                        { "registryUrl", s.RegistryUrl },
                        { "token", s.Token ?? "" },
                        { "enabled", s.Enabled },
                        { "isDefault", s.IsDefault }
                    });
                }
                var root = new Dictionary<string, object> { { "sources", list } };
                File.WriteAllText(SourcesPath, _json.Serialize(root), new UTF8Encoding(false));
            }
            catch { }
        }

        public List<ModuleSourceConfig> GetSourcesSnapshot()
        {
            lock (_lock) return new List<ModuleSourceConfig>(_sources);
        }

        public void AddOrUpdateSource(string id, string name, string url, string token, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            url = NormalizeRegistryUrl(url.Trim());
            lock (_lock)
            {
                ModuleSourceConfig existing = null;
                if (!string.IsNullOrWhiteSpace(id))
                    existing = _sources.Find(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                    existing = _sources.Find(x => string.Equals(x.RegistryUrl, url, StringComparison.OrdinalIgnoreCase));

                if (existing == null)
                {
                    existing = new ModuleSourceConfig
                    {
                        Id = string.IsNullOrWhiteSpace(id) ? ("src_" + DateTime.UtcNow.Ticks.ToString("x")) : SanitizeId(id),
                        IsDefault = false
                    };
                    _sources.Add(existing);
                }
                existing.Name = string.IsNullOrWhiteSpace(name) ? "Доп. источник" : name.Trim();
                existing.RegistryUrl = url;
                if (token != null) existing.Token = token.Trim();
                existing.Enabled = enabled;
                SaveSourcesUnlocked();
            }
            RaiseModulesChanged();
            RefreshCatalogAsync();
        }

        public void RemoveSource(string id)
        {
            if (string.Equals(id, "official", StringComparison.OrdinalIgnoreCase)) return;
            lock (_lock)
            {
                _sources.RemoveAll(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase) && !x.IsDefault);
                SaveSourcesUnlocked();
            }
            RaiseModulesChanged();
            RefreshCatalogAsync();
        }

        // Allow pasting shorthand like "Stocky-Vibecoding/DeskLite-Private" or repo URL
        private static string NormalizeRegistryUrl(string input)
        {
            if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                // Convert https://github.com/Owner/Repo -> GitHub API contents URL for registry.json
                if (input.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) &&
                    !input.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = input.Substring("https://github.com/".Length).Trim('/');
                    var parts = rest.Split('/');
                    if (parts.Length >= 2)
                        return "https://api.github.com/repos/" + parts[0] + "/" + parts[1] + "/contents/registry.json";
                }
                return input;
            }
            // Shorthand "Owner/Repo"
            if (input.Contains("/") && !input.Contains(" "))
            {
                var parts = input.Trim('/').Split('/');
                if (parts.Length >= 2)
                    return "https://api.github.com/repos/" + parts[0] + "/" + parts[1] + "/contents/registry.json";
            }
            return input;
        }

        // ==================== DISCOVERY & LOADING ====================

        public void LoadInstalledModules()
        {
            Directory.CreateDirectory(ModulesRootDir);
            CleanupStaleLockedFiles();
            var dirs = Directory.GetDirectories(ModulesRootDir);
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);

            foreach (var dir in dirs)
            {
                string manifestPath = Path.Combine(dir, "manifest.json");
                if (!File.Exists(manifestPath)) continue;
                try
                {
                    var rec = ReadModuleRecord(dir, manifestPath);
                    if (rec == null) continue;
                    lock (_lock)
                    {
                        _modules.RemoveAll(x => string.Equals(x.Manifest.Id, rec.Manifest.Id, StringComparison.OrdinalIgnoreCase));
                        _modules.Add(rec);
                    }
                    if (rec.Manifest.Enabled)
                        TryActivateModule(rec);
                }
                catch { }
            }

            lock (_lock)
            {
                _modules.Sort((a, b) =>
                {
                    int cmp = a.Manifest.TabOrder.CompareTo(b.Manifest.TabOrder);
                    return cmp != 0 ? cmp : string.Compare(a.Manifest.Name, b.Manifest.Name, StringComparison.OrdinalIgnoreCase);
                });
            }
            RaiseModulesChanged();
        }

        private LoadedModuleRecord ReadModuleRecord(string dir, string manifestPath)
        {
            string raw = File.ReadAllText(manifestPath, Encoding.UTF8);
            var d = _json.Deserialize<Dictionary<string, object>>(raw);
            if (d == null) return null;

            var m = new ModuleManifest
            {
                Id = SanitizeId(GetStr(d, "id", Path.GetFileName(dir))),
                Name = GetStr(d, "name", Path.GetFileName(dir)),
                Version = GetStr(d, "version", "1.0.0"),
                MinCoreVersion = GetStr(d, "minCoreVersion", "2.0.0"),
                Description = GetStr(d, "description", ""),
                Author = GetStr(d, "author", "Stocky"),
                IconSvg = GetStr(d, "iconSvg", "<circle cx=\"12\" cy=\"12\" r=\"9\"/>"),
                EntryDll = GetStr(d, "entryDll", "module.dll"),
                UiHtml = GetStr(d, "uiHtml", "ui.html"),
                TabOrder = GetInt(d, "tabOrder", 50),
                HasTab = GetBool(d, "hasTab", true),
                SourceId = GetStr(d, "sourceId", "local"),
                Enabled = GetBool(d, "enabled", true)
            };

            string uiContent = "";
            if (!string.IsNullOrWhiteSpace(m.UiHtml))
            {
                string uiPath = Path.Combine(dir, m.UiHtml);
                if (File.Exists(uiPath))
                    uiContent = File.ReadAllText(uiPath, Encoding.UTF8);
            }

            return new LoadedModuleRecord
            {
                Manifest = m,
                ModuleDir = dir,
                UiHtmlContent = uiContent,
                IsLoaded = false,
                LoadError = ""
            };
        }

        private void TryActivateModule(LoadedModuleRecord rec)
        {
            if (rec == null || rec.IsLoaded) return;
            try
            {
                if (!IsVersionCompatible(CORE_VERSION, rec.Manifest.MinCoreVersion))
                {
                    rec.LoadError = "Требуется DeskLite v" + rec.Manifest.MinCoreVersion + "+";
                    return;
                }

                string dllPath = Path.Combine(rec.ModuleDir, rec.Manifest.EntryDll);
                if (!File.Exists(dllPath))
                {
                    rec.LoadError = "Не найден файл " + rec.Manifest.EntryDll;
                    return;
                }

                // Load from byte array so the DLL on disk is NOT file-locked (allows seamless updates & uninstall!)
                byte[] rawBytes = File.ReadAllBytes(dllPath);
                Assembly asm = Assembly.Load(rawBytes);

                Type modType = null;
                foreach (var t in asm.GetTypes())
                {
                    if (!t.IsAbstract && !t.IsInterface && typeof(IDeskLiteModule).IsAssignableFrom(t))
                    {
                        modType = t;
                        break;
                    }
                }
                if (modType == null)
                {
                    rec.LoadError = "В сборке не найден класс IDeskLiteModule";
                    return;
                }

                var inst = (IDeskLiteModule)Activator.CreateInstance(modType);
                inst.Initialize(this);
                rec.Instance = inst;
                rec.IsLoaded = true;
                rec.LoadError = "";
            }
            catch (Exception ex)
            {
                var inner = ex.InnerException ?? ex;
                rec.LoadError = inner.Message;
            }
        }

        public List<LoadedModuleRecord> GetModulesSnapshot()
        {
            lock (_lock) return new List<LoadedModuleRecord>(_modules);
        }

        public List<CatalogModuleEntry> GetCatalogSnapshot()
        {
            lock (_lock) return new List<CatalogModuleEntry>(_catalog);
        }

        public LoadedModuleRecord FindModule(string id)
        {
            lock (_lock)
                return _modules.Find(x => string.Equals(x.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public bool AnyModuleBusy()
        {
            lock (_lock)
            {
                foreach (var m in _modules)
                    if (m.IsLoaded && m.Instance != null && m.Instance.IsBusyPreventingClose) return true;
            }
            return false;
        }

        public void SetModuleEnabled(string id, bool enabled)
        {
            var rec = FindModule(id);
            if (rec == null) return;

            rec.Manifest.Enabled = enabled;
            SaveManifest(rec);

            if (enabled)
            {
                if (!rec.IsLoaded)
                    TryActivateModule(rec);
                PushToast("Модуль включён: " + rec.Manifest.Name);
            }
            else
            {
                if (rec.IsLoaded && rec.Instance != null)
                {
                    try { rec.Instance.Dispose(); } catch { }
                    rec.Instance = null;
                    rec.IsLoaded = false;
                }
                _restartRequired = true;
                PushToast("Модуль отключён: " + rec.Manifest.Name);
            }

            RequestTrayRefresh();
            RaiseModulesChanged();
        }

        public void UninstallModule(string id)
        {
            var rec = FindModule(id);
            if (rec == null) return;

            string name = rec.Manifest.Name;
            if (rec.IsLoaded && rec.Instance != null)
            {
                try { rec.Instance.Dispose(); } catch { }
                rec.Instance = null;
                rec.IsLoaded = false;
            }

            lock (_lock)
                _modules.RemoveAll(x => string.Equals(x.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));

            try
            {
                string rootFull = Path.GetFullPath(ModulesRootDir);
                if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString()))
                    rootFull += Path.DirectorySeparatorChar;
                string modFull = Path.GetFullPath(rec.ModuleDir);
                if (modFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) && Directory.Exists(modFull))
                    Directory.Delete(modFull, true);
            }
            catch
            {
                _restartRequired = true;
            }

            RequestTrayRefresh();
            RaiseModulesChanged();
            PushToast("Модуль удалён: " + name);
        }

        private void SaveManifest(LoadedModuleRecord rec)
        {
            try
            {
                var m = rec.Manifest;
                var d = new Dictionary<string, object>
                {
                    { "id", m.Id },
                    { "name", m.Name },
                    { "version", m.Version },
                    { "minCoreVersion", m.MinCoreVersion },
                    { "description", m.Description },
                    { "author", m.Author },
                    { "iconSvg", m.IconSvg },
                    { "entryDll", m.EntryDll },
                    { "uiHtml", m.UiHtml },
                    { "tabOrder", m.TabOrder },
                    { "hasTab", m.HasTab },
                    { "sourceId", m.SourceId },
                    { "enabled", m.Enabled }
                };
                File.WriteAllText(Path.Combine(rec.ModuleDir, "manifest.json"), _json.Serialize(d), new UTF8Encoding(false));
            }
            catch { }
        }

        // ==================== CATALOG FETCH & INSTALL ====================

        public void RefreshCatalogAsync()
        {
            if (_isRefreshingCatalog) return;
            _isRefreshingCatalog = true;
            _catalogError = "";
            RaiseModulesChanged();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var all = new List<CatalogModuleEntry>();
                var errors = new List<string>();
                var sources = GetSourcesSnapshot();

                foreach (var src in sources)
                {
                    if (!src.Enabled || string.IsNullOrWhiteSpace(src.RegistryUrl)) continue;
                    try
                    {
                        string text = HttpDownloadText(src.RegistryUrl, src.Token, true);
                        if (string.IsNullOrWhiteSpace(text)) continue;

                        var root = _json.Deserialize<Dictionary<string, object>>(text);
                        if (root == null || !root.ContainsKey("modules")) continue;
                        var items = root["modules"] as System.Collections.IEnumerable;
                        if (items == null) continue;

                        foreach (var o in items)
                        {
                            var d = o as Dictionary<string, object>;
                            if (d == null) continue;
                            var entry = new CatalogModuleEntry
                            {
                                Id = SanitizeId(GetStr(d, "id", "")),
                                Name = GetStr(d, "name", ""),
                                Version = GetStr(d, "version", "1.0.0"),
                                MinCoreVersion = GetStr(d, "minCoreVersion", "2.0.0"),
                                Description = GetStr(d, "description", ""),
                                IconSvg = GetStr(d, "iconSvg", "<circle cx=\"12\" cy=\"12\" r=\"9\"/>"),
                                DownloadUrl = GetStr(d, "downloadUrl", ""),
                                Sha256 = GetStr(d, "sha256", ""),
                                SizeBytes = GetLong(d, "sizeBytes", 0),
                                SourceId = src.Id,
                                SourceName = src.Name,
                                Channel = GetStr(d, "channel", src.IsDefault ? "public" : "private")
                            };
                            if (!string.IsNullOrEmpty(entry.Id) && !string.IsNullOrEmpty(entry.DownloadUrl))
                            {
                                all.RemoveAll(x => string.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
                                all.Add(entry);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Add(src.Name + ": " + ex.Message);
                    }
                }

                lock (_lock)
                {
                    _catalog.Clear();
                    _catalog.AddRange(all);
                }
                _catalogError = string.Join(" | ", errors.ToArray());
                _isRefreshingCatalog = false;
                RaiseModulesChanged();
            });
        }

        public void InstallFromCatalogAsync(string moduleId)
        {
            CatalogModuleEntry entry = null;
            ModuleSourceConfig source = null;
            lock (_lock)
            {
                entry = _catalog.Find(x => string.Equals(x.Id, moduleId, StringComparison.OrdinalIgnoreCase));
                if (entry != null)
                    source = _sources.Find(x => string.Equals(x.Id, entry.SourceId, StringComparison.OrdinalIgnoreCase));
            }
            if (entry == null)
            {
                PushToast("Модуль не найден в каталоге");
                return;
            }
            if (!IsVersionCompatible(CORE_VERSION, entry.MinCoreVersion))
            {
                PushToast("Нужен DeskLite v" + entry.MinCoreVersion + " или выше");
                return;
            }

            if (_isInstalling) return;
            _isInstalling = true;
            _installStatus = "Скачивание " + entry.Name + "...";
            RaiseModulesChanged();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                string tmpZip = Path.Combine(Path.GetTempPath(), "desklite_mod_" + entry.Id + "_" + Guid.NewGuid().ToString("N") + ".zip");
                try
                {
                    string token = source != null ? source.Token : "";
                    HttpDownloadFile(entry.DownloadUrl, token, tmpZip);

                    if (!string.IsNullOrWhiteSpace(entry.Sha256))
                    {
                        _installStatus = "Проверка SHA-256 (" + entry.Name + ")...";
                        RaiseModulesChanged();
                        string actual = ComputeSha256Hex(tmpZip);
                        if (!string.Equals(actual, entry.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            // Auto-recheck fresh registry once in case GitHub Release updated faster than CDN/cached catalog
                            string freshSha = TryFetchFreshModuleSha256(source, entry.Id);
                            if (!string.IsNullOrWhiteSpace(freshSha) &&
                                string.Equals(actual, freshSha.Trim(), StringComparison.OrdinalIgnoreCase))
                            {
                                entry.Sha256 = freshSha.Trim();
                            }
                            else
                            {
                                throw new Exception("Контрольная сумма SHA-256 не совпала! Нажмите «Обновить каталог» и повторите.");
                            }
                        }
                    }

                    _installStatus = "Установка " + entry.Name + "...";
                    RaiseModulesChanged();
                    InstallZipBlocking(tmpZip, entry.SourceId);
                }
                catch (Exception ex)
                {
                    PushToast("Ошибка установки модуля: " + ex.Message);
                }
                finally
                {
                    try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                    _isInstalling = false;
                    _installStatus = "";
                    RaiseModulesChanged();
                }
            });
        }

        public void InstallFromLocalZipAsync(string zipPath)
        {
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath)) return;
            if (_isInstalling) return;
            _isInstalling = true;
            _installStatus = "Установка " + Path.GetFileName(zipPath) + "...";
            RaiseModulesChanged();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    InstallZipBlocking(zipPath, "local");
                }
                catch (Exception ex)
                {
                    PushToast("Ошибка установки .zip: " + ex.Message);
                }
                finally
                {
                    _isInstalling = false;
                    _installStatus = "";
                    RaiseModulesChanged();
                }
            });
        }

        private static bool IsSafeModuleId(string modId)
        {
            if (string.IsNullOrEmpty(modId) || modId.Length > 64) return false;
            for (int i = 0; i < modId.Length; i++)
            {
                char c = modId[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') || c == '-' || c == '_';
                if (!ok) return false;
            }
            return true;
        }

        private static void ExtractZipSafe(string zipPath, string destDir)
        {
            string rootFull = Path.GetFullPath(destDir);
            if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString()))
                rootFull += Path.DirectorySeparatorChar;

            using (var za = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in za.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    string rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                    string outPath = Path.GetFullPath(Path.Combine(destDir, rel));
                    if (!outPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("Небезопасный путь внутри ZIP-архива");
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                    entry.ExtractToFile(outPath, true);
                }
            }
        }

        private void InstallZipBlocking(string zipPath, string sourceId)
        {
            string tmpExtract = Path.Combine(Path.GetTempPath(), "desklite_ext_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpExtract);
            try
            {
                ExtractZipSafe(zipPath, tmpExtract);

                // Find manifest.json at root or 1 level deep
                string srcRoot = tmpExtract;
                string manifestFile = Path.Combine(srcRoot, "manifest.json");
                if (!File.Exists(manifestFile))
                {
                    foreach (var sub in Directory.GetDirectories(tmpExtract))
                    {
                        string cand = Path.Combine(sub, "manifest.json");
                        if (File.Exists(cand))
                        {
                            srcRoot = sub;
                            manifestFile = cand;
                            break;
                        }
                    }
                }
                if (!File.Exists(manifestFile))
                    throw new Exception("В архиве отсутствует manifest.json");

                var previewRec = ReadModuleRecord(srcRoot, manifestFile);
                if (previewRec == null || !IsSafeModuleId(previewRec.Manifest.Id))
                    throw new Exception("Некорректный или небезопасный ID в manifest.json");

                if (!IsVersionCompatible(CORE_VERSION, previewRec.Manifest.MinCoreVersion))
                    throw new Exception("Требуется DeskLite v" + previewRec.Manifest.MinCoreVersion + "+");

                string modId = previewRec.Manifest.Id;
                var existing = FindModule(modId);
                bool wasAlreadyLoaded = existing != null && existing.IsLoaded;

                if (existing != null && existing.Instance != null)
                {
                    try { existing.Instance.Dispose(); } catch { }
                    existing.Instance = null;
                    existing.IsLoaded = false;
                }

                string targetDir = Path.Combine(ModulesRootDir, modId);
                Directory.CreateDirectory(targetDir);

                // Copy files preserving user's existing config.json!
                // If a native DLL (e.g. DeskLiteFrameGen.dll / DeskLiteFlyHigh.dll) is currently loaded in DeskLite.exe,
                // NTFS allows renaming an in-use DLL to *.old_<ticks> before writing the updated file cleanly.
                foreach (var srcFile in Directory.GetFiles(srcRoot, "*", SearchOption.AllDirectories))
                {
                    string rel = srcFile.Substring(srcRoot.Length).TrimStart('\\', '/');
                    string dstFile = Path.Combine(targetDir, rel);
                    if (string.Equals(rel, "config.json", StringComparison.OrdinalIgnoreCase) && File.Exists(dstFile))
                        continue;
                    if (string.Equals(rel, "module_config.json", StringComparison.OrdinalIgnoreCase) && File.Exists(dstFile))
                        continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dstFile));
                    CopyFileReplaceLocked(srcFile, dstFile);
                }

                var installed = ReadModuleRecord(targetDir, Path.Combine(targetDir, "manifest.json"));
                installed.Manifest.SourceId = sourceId;
                installed.Manifest.Enabled = true;
                SaveManifest(installed);

                lock (_lock)
                {
                    _modules.RemoveAll(x => string.Equals(x.Manifest.Id, modId, StringComparison.OrdinalIgnoreCase));
                    _modules.Add(installed);
                    _modules.Sort((a, b) =>
                    {
                        int cmp = a.Manifest.TabOrder.CompareTo(b.Manifest.TabOrder);
                        return cmp != 0 ? cmp : string.Compare(a.Manifest.Name, b.Manifest.Name, StringComparison.OrdinalIgnoreCase);
                    });
                }

                // Activate immediately (safe because DLLs are loaded via byte[]!)
                TryActivateModule(installed);
                if (wasAlreadyLoaded) _restartRequired = true;

                RequestTrayRefresh();
                RaiseModulesChanged();
                PushToast("Установлен модуль: " + installed.Manifest.Name + " v" + installed.Manifest.Version);
            }
            finally
            {
                try { Directory.Delete(tmpExtract, true); } catch { }
            }
        }

        private void CleanupStaleLockedFiles()
        {
            try
            {
                foreach (var old in Directory.GetFiles(ModulesRootDir, "*.old_*", SearchOption.AllDirectories))
                {
                    try { File.Delete(old); } catch { }
                }
            }
            catch { }
        }

        private static void CopyFileReplaceLocked(string srcFile, string dstFile)
        {
            try
            {
                File.Copy(srcFile, dstFile, true);
            }
            catch (Exception ex)
            {
                if (!(ex is IOException) && !(ex is UnauthorizedAccessException))
                    throw;

                // NTFS allows renaming an in-use native DLL (e.g. DeskLiteFrameGen.dll / DeskLiteFlyHigh.dll)
                // so the new binary can be placed immediately and the old file gets deleted on next launch.
                string stale = dstFile + ".old_" + DateTime.UtcNow.Ticks;
                File.Move(dstFile, stale);
                File.Copy(srcFile, dstFile, true);
            }
        }

        // ==================== HTTP HELPERS (PUBLIC + PRIVATE GITHUB + BOOSTY BEARER) ====================

        private string TryFetchFreshModuleSha256(ModuleSourceConfig source, string moduleId)
        {
            if (source == null || string.IsNullOrWhiteSpace(source.RegistryUrl)) return null;
            try
            {
                string text = HttpDownloadText(source.RegistryUrl, source.Token, true);
                if (string.IsNullOrWhiteSpace(text)) return null;
                var root = _json.Deserialize<Dictionary<string, object>>(text);
                if (root == null || !root.ContainsKey("modules")) return null;
                var items = root["modules"] as System.Collections.IEnumerable;
                if (items == null) return null;
                foreach (var o in items)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    string id = SanitizeId(GetStr(d, "id", ""));
                    if (string.Equals(id, moduleId, StringComparison.OrdinalIgnoreCase))
                        return GetStr(d, "sha256", "");
                }
            }
            catch { }
            return null;
        }

        private static string HttpDownloadText(string url, string token, bool isGithubRaw)
        {
            string reqUrl = url;
            // Bust Fastly/WinINet cache on raw.githubusercontent.com so fresh registry.json is always fetched immediately after CI
            if (isGithubRaw && reqUrl.IndexOf("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                reqUrl += (reqUrl.IndexOf('?') >= 0 ? "&" : "?") + "_ts=" + DateTime.UtcNow.Ticks;
            }
            var req = (HttpWebRequest)WebRequest.Create(reqUrl);
            req.Method = "GET";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            req.UserAgent = "DeskLite/" + CORE_VERSION;
            req.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            req.Headers["Cache-Control"] = "no-cache, no-store";
            if (!string.IsNullOrWhiteSpace(token) && reqUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                req.Headers["Authorization"] = "Bearer " + token.Trim();
            if (isGithubRaw && reqUrl.IndexOf("api.github.com", StringComparison.OrdinalIgnoreCase) >= 0)
                req.Accept = "application/vnd.github.raw+json";

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }

        private static void HttpDownloadFile(string url, string token, string dstPath)
        {
            bool isGhAsset = url.IndexOf("api.github.com/repos/", StringComparison.OrdinalIgnoreCase) >= 0 &&
                             url.IndexOf("/releases/assets/", StringComparison.OrdinalIgnoreCase) >= 0;

            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 30000;
            req.ReadWriteTimeout = 60000;
            req.UserAgent = "DeskLite/" + CORE_VERSION;
            req.AllowAutoRedirect = false; // Don't forward Authorization header to redirected S3/Azure blob!

            if (!string.IsNullOrWhiteSpace(token) && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                req.Headers["Authorization"] = "Bearer " + token.Trim();
            if (isGhAsset)
                req.Accept = "application/octet-stream";

            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                int code = (int)resp.StatusCode;
                if (code >= 300 && code < 400)
                {
                    string loc = resp.Headers["Location"];
                    if (string.IsNullOrWhiteSpace(loc)) throw new Exception("Пустой редирект загрузки");
                    var req2 = (HttpWebRequest)WebRequest.Create(loc);
                    req2.Method = "GET";
                    req2.Timeout = 30000;
                    req2.ReadWriteTimeout = 60000;
                    req2.UserAgent = "DeskLite/" + CORE_VERSION;
                    using (var resp2 = (HttpWebResponse)req2.GetResponse())
                    using (var s2 = resp2.GetResponseStream())
                    using (var fs2 = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        s2.CopyTo(fs2);
                    return;
                }

                using (var s = resp.GetResponseStream())
                using (var fs = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    s.CopyTo(fs);
            }
        }

        private static string ComputeSha256Hex(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(filePath))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        public static bool IsVersionCompatible(string currentVer, string minVer)
        {
            if (string.IsNullOrWhiteSpace(minVer)) return true;
            try
            {
                Version cur = new Version(currentVer);
                Version req = new Version(minVer);
                return cur >= req;
            }
            catch { return true; }
        }

        // ==================== DISPATCH TO MODULES ====================

        public void DispatchTelemetryTick()
        {
            var snap = GetTelemetry();
            foreach (var m in GetModulesSnapshot())
            {
                if (!m.IsLoaded || m.Instance == null) continue;
                try { m.Instance.OnTelemetryTick(snap); } catch { }
            }
        }

        public void DispatchFastTick()
        {
            foreach (var m in GetModulesSnapshot())
            {
                if (!m.IsLoaded || m.Instance == null) continue;
                try { m.Instance.OnFastTick(); } catch { }
            }
        }

        public void DispatchSystemEvent(string eventName)
        {
            foreach (var m in GetModulesSnapshot())
            {
                if (!m.IsLoaded || m.Instance == null) continue;
                try { m.Instance.OnSystemEvent(eventName); } catch { }
            }
        }

        public List<ToolStripItem> CollectTrayItems()
        {
            var items = new List<ToolStripItem>();
            foreach (var grp in CollectTrayItemsByModule())
                items.AddRange(grp.Value);
            return items;
        }

        public List<KeyValuePair<string, List<ToolStripItem>>> CollectTrayItemsByModule()
        {
            var result = new List<KeyValuePair<string, List<ToolStripItem>>>();
            foreach (var m in GetModulesSnapshot())
            {
                if (!m.IsLoaded || m.Instance == null) continue;
                try
                {
                    var sub = m.Instance.BuildTrayItems();
                    if (sub == null) continue;
                    var list = new List<ToolStripItem>();
                    foreach (var it in sub) if (it != null) list.Add(it);
                    if (list.Count > 0)
                        result.Add(new KeyValuePair<string, List<ToolStripItem>>(m.Manifest.Id ?? "", list));
                }
                catch { }
            }
            return result;
        }

        public void DispatchModuleCommand(string moduleId, string cmd, Dictionary<string, object> payload)
        {
            var rec = FindModule(moduleId);
            if (rec == null || !rec.IsLoaded || rec.Instance == null) return;
            try { rec.Instance.OnCommand(cmd, payload ?? new Dictionary<string, object>()); } catch { }
        }

        public bool DispatchCliArgs(string[] args)
        {
            foreach (var m in GetModulesSnapshot())
            {
                if (!m.IsLoaded || m.Instance == null) continue;
                try
                {
                    if (m.Instance.HandleCliArgs(args)) return true;
                }
                catch { }
            }
            return false;
        }

        public void RequestAppRestart()
        {
            var h = RestartAppRequested;
            if (h != null) h();
        }

        // ==================== IModuleHost IMPLEMENTATION ====================

        public TelemetrySnapshot GetTelemetry()
        {
            return new TelemetrySnapshot
            {
                CpuPct = _stats != null ? _stats.CpuPercent : 0,
                CpuTemp = _stats != null ? _stats.CpuTempC : 0,
                GpuPct = _stats != null ? _stats.GpuPercent : 0,
                GpuTemp = _stats != null ? _stats.GpuTempC : 0,
                VramPct = _stats != null ? _stats.GpuVramPercent : 0,
                GpuW = _stats != null ? _stats.GpuPowerW : 0,
                RamPct = _stats != null ? _stats.RamPercent : 0,
                RamUsedGb = _stats != null ? (float)_stats.RamUsedGb : 0f,
                RamTotalGb = _stats != null ? (float)_stats.RamTotalGb : 0f,
                DiskPct = _stats != null ? _stats.DiskPercent : 0,
                DisplayHz = 60f
            };
        }

        public void PushModuleState(string moduleId, object statePayload)
        {
            var h = ModuleStatePushed;
            if (h != null) { try { h(moduleId, statePayload); } catch { } }
        }

        public void PushModuleEvent(string moduleId, string eventName, object data)
        {
            var h = ModuleEventPushed;
            if (h != null) { try { h(moduleId, eventName, data); } catch { } }
        }

        public void PushToast(string message)
        {
            var h = ToastRequested;
            if (h != null) { try { h(message); } catch { } }
        }

        public void RequestFullStatePush()
        {
            var h = FullStateRequested;
            if (h != null) { try { h(); } catch { } }
        }

        public void RequestTrayRefresh()
        {
            var h = TrayRefreshRequested;
            if (h != null) { try { h(); } catch { } }
        }

        public void RunOnUiThread(Action action)
        {
            if (action == null) return;
            try
            {
                if (_uiHost != null && !_uiHost.IsDisposed && _uiHost.IsHandleCreated)
                {
                    if (_uiHost.InvokeRequired) _uiHost.BeginInvoke(action);
                    else action();
                    return;
                }
            }
            catch { }
            try { action(); } catch { }
        }

        public void OpenModuleTab(string moduleId)
        {
            var h = OpenTabRequested;
            if (h != null) { try { h(moduleId); } catch { } }
        }

        public void RegisterSharedAction(string key, Action action)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            lock (_lock)
            {
                if (action == null) _sharedActions.Remove(key);
                else _sharedActions[key] = action;
            }
        }

        public void InvokeSharedAction(string key)
        {
            Action a = null;
            lock (_lock) { _sharedActions.TryGetValue(key, out a); }
            if (a != null) { try { a(); } catch { } }
        }

        public void RegisterSharedData(string key, Func<object> provider)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            lock (_lock)
            {
                if (provider == null) _sharedData.Remove(key);
                else _sharedData[key] = provider;
            }
        }

        public object GetSharedData(string key)
        {
            Func<object> fn = null;
            lock (_lock) { _sharedData.TryGetValue(key, out fn); }
            if (fn != null) { try { return fn(); } catch { } }
            return null;
        }

        public Dictionary<string, object> LoadModuleConfig(string moduleId)
        {
            try
            {
                string path = Path.Combine(GetModuleDir(moduleId), "module_config.json");
                if (File.Exists(path))
                {
                    var d = _json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
                    if (d != null) return d;
                }
            }
            catch { }
            return new Dictionary<string, object>();
        }

        public void SaveModuleConfig(string moduleId, Dictionary<string, object> config)
        {
            try
            {
                string path = Path.Combine(GetModuleDir(moduleId), "module_config.json");
                File.WriteAllText(path, _json.Serialize(config ?? new Dictionary<string, object>()), new UTF8Encoding(false));
            }
            catch { }
        }

        private void RaiseModulesChanged()
        {
            var h = ModulesChanged;
            if (h != null) { try { h(); } catch { } }
        }

        private static string GetStr(Dictionary<string, object> d, string k, string def)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            return Convert.ToString(d[k]);
        }

        private static int GetInt(Dictionary<string, object> d, string k, int def)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            try { return Convert.ToInt32(d[k]); } catch { return def; }
        }

        private static long GetLong(Dictionary<string, object> d, string k, long def)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            try { return Convert.ToInt64(d[k]); } catch { return def; }
        }

        private static bool GetBool(Dictionary<string, object> d, string k, bool def)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            try { return Convert.ToBoolean(d[k]); } catch { return def; }
        }

        public void Dispose()
        {
            foreach (var m in GetModulesSnapshot())
            {
                if (m.IsLoaded && m.Instance != null)
                {
                    try { m.Instance.Dispose(); } catch { }
                    m.Instance = null;
                    m.IsLoaded = false;
                }
            }
        }
    }
}

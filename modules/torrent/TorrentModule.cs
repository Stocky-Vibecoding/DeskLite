using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using DeskLite;
using DeskLite.Contracts;

namespace DeskLite.Modules.Torrent
{
    public class TorrentModule : IDeskLiteModule
    {
        public string Id { get { return "torrent"; } }
        public bool IsBusyPreventingClose { get { return _mgr != null && _mgr.IsInstalling; } }

        private IModuleHost _host;
        private TorrentManager _mgr;
        private bool _assocEnabled;

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _mgr = new TorrentManager();
            _assocEnabled = TorrentManager.IsAssociatedWithDeskLite();

            LoadConfig();

            _mgr.StateChanged += () =>
            {
                _host.PushModuleState(Id, GetState());
                _host.RequestTrayRefresh();
            };
            _mgr.PreviewReady += payload =>
            {
                _host.PushModuleEvent(Id, "preview", payload);
            };
            _mgr.ToastRequested += msg =>
            {
                _host.PushToast(msg);
            };
        }

        private void LoadConfig()
        {
            try
            {
                var cfg = _host.LoadModuleConfig(Id);
                if (cfg.ContainsKey("downloadDir") && !string.IsNullOrWhiteSpace(Convert.ToString(cfg["downloadDir"])))
                    _mgr.DownloadDir = Convert.ToString(cfg["downloadDir"]);
                if (cfg.ContainsKey("proxyMode"))
                    _mgr.ProxyMode = Convert.ToInt32(cfg["proxyMode"]);
                if (cfg.ContainsKey("autoTrackers"))
                    _mgr.AutoTrackers = Convert.ToBoolean(cfg["autoTrackers"]);
                if (cfg.ContainsKey("sequentialDownload"))
                    _mgr.SequentialDownload = Convert.ToBoolean(cfg["sequentialDownload"]);
                if (cfg.ContainsKey("forceEncryption"))
                    _mgr.ForceEncryption = Convert.ToBoolean(cfg["forceEncryption"]);
                if (cfg.ContainsKey("seedAfterComplete"))
                    _mgr.SeedAfterComplete = Convert.ToBoolean(cfg["seedAfterComplete"]);
                if (cfg.ContainsKey("maxDownloadKbps"))
                    _mgr.MaxDownloadKbps = Convert.ToInt32(cfg["maxDownloadKbps"]);
                if (cfg.ContainsKey("maxUploadKbps"))
                    _mgr.MaxUploadKbps = Convert.ToInt32(cfg["maxUploadKbps"]);
                if (cfg.ContainsKey("gameAutoThrottle"))
                    _mgr.GameAutoThrottle = Convert.ToBoolean(cfg["gameAutoThrottle"]);
                if (cfg.ContainsKey("gameLimitKbps"))
                    _mgr.GameLimitKbps = Convert.ToInt32(cfg["gameLimitKbps"]);
            }
            catch { }
        }

        private void SaveConfig()
        {
            try
            {
                _host.SaveModuleConfig(Id, new Dictionary<string, object>
                {
                    { "downloadDir", _mgr.DownloadDir ?? "" },
                    { "proxyMode", _mgr.ProxyMode },
                    { "autoTrackers", _mgr.AutoTrackers },
                    { "sequentialDownload", _mgr.SequentialDownload },
                    { "forceEncryption", _mgr.ForceEncryption },
                    { "seedAfterComplete", _mgr.SeedAfterComplete },
                    { "maxDownloadKbps", _mgr.MaxDownloadKbps },
                    { "maxUploadKbps", _mgr.MaxUploadKbps },
                    { "gameAutoThrottle", _mgr.GameAutoThrottle },
                    { "gameLimitKbps", _mgr.GameLimitKbps }
                });
            }
            catch { }
        }

        public object GetState()
        {
            var items = new List<object>();
            foreach (var it in _mgr.GetItemsSnapshot())
            {
                items.Add(new Dictionary<string, object>
                {
                    { "gid", it.gid },
                    { "name", it.name },
                    { "status", it.status },
                    { "errorMessage", it.errorMessage ?? "" },
                    { "totalLength", it.totalLength },
                    { "completedLength", it.completedLength },
                    { "downloadSpeed", it.downloadSpeed },
                    { "uploadSpeed", it.uploadSpeed },
                    { "connections", it.connections },
                    { "numSeeders", it.numSeeders },
                    { "pct", it.pct },
                    { "etaText", it.etaText ?? "" },
                    { "dir", it.dir ?? "" },
                    { "targetPath", it.targetPath ?? "" }
                });
            }

            return new Dictionary<string, object>
            {
                { "installed", _mgr.IsInstalled },
                { "installing", _mgr.IsInstalling },
                { "installPct", _mgr.InstallPct },
                { "fetchingMeta", _mgr.IsFetchingMeta },
                { "running", _mgr.IsEngineRunning },
                { "statusText", _mgr.StatusText ?? "" },
                { "routeBadge", _mgr.RouteBadge ?? "" },
                { "lastError", _mgr.LastError ?? "" },
                { "downSpeed", _mgr.TotalDownSpeed },
                { "upSpeed", _mgr.TotalUpSpeed },
                { "activeCount", _mgr.ActiveCount },
                { "gameThrottled", _mgr.IsGameThrottled },
                { "downloadDir", _mgr.DownloadDir ?? "" },
                { "proxyMode", _mgr.ProxyMode },
                { "autoTrackers", _mgr.AutoTrackers },
                { "sequentialDownload", _mgr.SequentialDownload },
                { "forceEncryption", _mgr.ForceEncryption },
                { "seedAfterComplete", _mgr.SeedAfterComplete },
                { "maxDownloadKbps", _mgr.MaxDownloadKbps },
                { "maxUploadKbps", _mgr.MaxUploadKbps },
                { "gameAutoThrottle", _mgr.GameAutoThrottle },
                { "gameLimitKbps", _mgr.GameLimitKbps },
                { "assocOk", _assocEnabled },
                { "items", items }
            };
        }

        public List<QuickTileInfo> GetQuickTiles()
        {
            string st = _mgr.IsInstalling ? (_mgr.InstallPct + "%")
                : (_mgr.ActiveCount > 0 ? (_mgr.ActiveCount + " АКТ.") : (_mgr.IsInstalled ? "ГОТОВ" : "УСТАНОВИТЬ"));
            return new List<QuickTileInfo>
            {
                new QuickTileInfo
                {
                    Id = "torrent",
                    ModuleId = Id,
                    Title = "Торренты",
                    StateText = st,
                    MetaText = _mgr.StatusText ?? "Трекеры через прокси • пиры напрямую",
                    StyleClass = _mgr.ActiveCount > 0 ? "active" : "",
                    IconSvg = "<path d=\"M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4\"/><polyline points=\"7 10 12 15 17 10\"/><line x1=\"12\" y1=\"15\" x2=\"12\" y2=\"3\"/>",
                    ActionCmd = "openTab"
                }
            };
        }

        public string GetSidebarDotClass()
        {
            if (_mgr == null) return "off";
            if (_mgr.ActiveCount > 0) return "on";
            if (_mgr.IsEngineRunning) return "cyan";
            return "off";
        }

        public List<HotkeyDisplayInfo> GetHotkeysSummary() { return new List<HotkeyDisplayInfo>(); }

        public void OnCommand(string cmd, Dictionary<string, object> data)
        {
            switch (cmd)
            {
                case "openTab":
                    _host.OpenModuleTab(Id);
                    break;
                case "install":
                    _mgr.InstallEngineAsync();
                    break;
                case "pickTorrent":
                    _host.RunOnUiThread(() =>
                    {
                        using (var dlg = new OpenFileDialog
                        {
                            Title = "Выберите .torrent файл",
                            Filter = "Торрент-файлы (*.torrent)|*.torrent|Все файлы (*.*)|*.*"
                        })
                        {
                            if (dlg.ShowDialog() == DialogResult.OK)
                                _mgr.AddTorrentOrMagnetAsync(dlg.FileName, true);
                        }
                    });
                    break;
                case "addInput":
                    if (data != null && data.ContainsKey("input"))
                    {
                        string input = Convert.ToString(data["input"] ?? "");
                        bool preview = data.ContainsKey("preview") && Convert.ToBoolean(data["preview"]);
                        _mgr.AddTorrentOrMagnetAsync(input, preview);
                    }
                    break;
                case "addTorrentBase64":
                    if (data != null && data.ContainsKey("b64"))
                    {
                        string name = data.ContainsKey("name") ? Convert.ToString(data["name"] ?? "") : "dropped.torrent";
                        string b64 = Convert.ToString(data["b64"] ?? "");
                        bool preview = !data.ContainsKey("preview") || Convert.ToBoolean(data["preview"]);
                        _mgr.AddTorrentBase64Async(name, b64, preview);
                    }
                    break;
                case "pasteClipboard":
                    _host.RunOnUiThread(() =>
                    {
                        try
                        {
                            string clip = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
                            if (!string.IsNullOrEmpty(clip))
                                _host.PushModuleEvent(Id, "clipboardText", new Dictionary<string, object> { { "text", clip } });
                            else
                                _host.PushToast("Буфер обмена пуст");
                        }
                        catch { }
                    });
                    break;
                case "confirmAdd":
                    if (data != null && data.ContainsKey("sourcePath"))
                    {
                        string srcPath = Convert.ToString(data["sourcePath"] ?? "");
                        string sel = data.ContainsKey("selectFiles") ? Convert.ToString(data["selectFiles"] ?? "") : "";
                        _mgr.AddTorrentFileConfirmed(srcPath, sel);
                    }
                    break;
                case "pickDir":
                    _host.RunOnUiThread(() =>
                    {
                        using (var dlg = new FolderBrowserDialog
                        {
                            Description = "Папка для сохранения загрузок торрентов",
                            ShowNewFolderButton = true
                        })
                        {
                            if (Directory.Exists(_mgr.DownloadDir)) dlg.SelectedPath = _mgr.DownloadDir;
                            if (dlg.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                            {
                                _mgr.DownloadDir = dlg.SelectedPath;
                                SaveConfig();
                                _mgr.ApplySettingsLive();
                                _host.PushModuleState(Id, GetState());
                            }
                        }
                    });
                    break;
                case "openDownloadDir":
                    try
                    {
                        Directory.CreateDirectory(_mgr.DownloadDir);
                        Process.Start("explorer.exe", _mgr.DownloadDir);
                    }
                    catch { }
                    break;
                case "openItem":
                    if (data != null && data.ContainsKey("path"))
                    {
                        string p = (Convert.ToString(data["path"] ?? "") ?? "").Trim();
                        if (p.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0) break;
                        try
                        {
                            if (File.Exists(p))
                                Process.Start("explorer.exe", "/select,\"" + p + "\"");
                            else if (Directory.Exists(p))
                                Process.Start("explorer.exe", "\"" + p + "\"");
                            else if (Directory.Exists(_mgr.DownloadDir))
                                Process.Start("explorer.exe", "\"" + _mgr.DownloadDir + "\"");
                        }
                        catch { }
                    }
                    break;
                case "refreshTrackers":
                    _mgr.RefreshTrackersAsync();
                    break;
                case "pause":
                case "resume":
                case "remove":
                case "removeWithFiles":
                    if (data != null && data.ContainsKey("gid"))
                        _mgr.ControlItemAsync(cmd, Convert.ToString(data["gid"] ?? ""));
                    break;
                case "pauseAll":
                case "resumeAll":
                case "clearCompleted":
                    _mgr.ControlItemAsync(cmd, "");
                    break;
                case "set":
                    if (data != null && data.ContainsKey("key") && data.ContainsKey("value"))
                    {
                        string k = Convert.ToString(data["key"]);
                        object v = data["value"];
                        switch (k)
                        {
                            case "proxyMode": _mgr.ProxyMode = Convert.ToInt32(v); break;
                            case "autoTrackers": _mgr.AutoTrackers = Convert.ToBoolean(v); break;
                            case "sequentialDownload": _mgr.SequentialDownload = Convert.ToBoolean(v); break;
                            case "forceEncryption": _mgr.ForceEncryption = Convert.ToBoolean(v); break;
                            case "seedAfterComplete": _mgr.SeedAfterComplete = Convert.ToBoolean(v); break;
                            case "maxDownloadKbps": _mgr.MaxDownloadKbps = Convert.ToInt32(v); break;
                            case "maxUploadKbps": _mgr.MaxUploadKbps = Convert.ToInt32(v); break;
                            case "gameAutoThrottle": _mgr.GameAutoThrottle = Convert.ToBoolean(v); break;
                            case "gameLimitKbps": _mgr.GameLimitKbps = Convert.ToInt32(v); break;
                            case "assocOk":
                                _assocEnabled = Convert.ToBoolean(v);
                                TorrentManager.SaveAssociation(_assocEnabled);
                                break;
                        }
                        SaveConfig();
                        _mgr.ApplySettingsLive();
                        _host.PushModuleState(Id, GetState());
                    }
                    break;
            }
        }

        public IEnumerable<ToolStripItem> BuildTrayItems()
        {
            string lbl = _mgr.ActiveCount > 0
                ? ("Торренты: " + _mgr.ActiveCount + " акт.")
                : "Торренты: открыть";
            var item = new ToolStripMenuItem(lbl);
            item.Click += (s, e) => _host.OpenModuleTab(Id);
            return new ToolStripItem[] { item };
        }

        public void OnTelemetryTick(TelemetrySnapshot stats) { }
        public void OnFastTick() { }

        public void OnSystemEvent(string ev)
        {
            if (ev == "shutdown" && _mgr != null)
                _mgr.StopForShutdown();
        }

        public bool HandleCliArgs(string[] args)
        {
            if (args == null) return false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--add-torrent", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    _host.OpenModuleTab(Id);
                    _mgr.AddTorrentOrMagnetAsync(args[i + 1], true);
                    return true;
                }
                if (a.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) ||
                    (a.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) && File.Exists(a)))
                {
                    _host.OpenModuleTab(Id);
                    _mgr.AddTorrentOrMagnetAsync(a, true);
                    return true;
                }
            }
            return false;
        }

        public void Dispose()
        {
            if (_mgr != null) _mgr.Dispose();
        }
    }
}

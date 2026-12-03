using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace DeskLite.Contracts
{
    public class ModuleManifest
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Version { get; set; }
        public string MinCoreVersion { get; set; }
        public string Description { get; set; }
        public string Author { get; set; }
        public string IconSvg { get; set; }
        public string EntryDll { get; set; }
        public string UiHtml { get; set; }
        public int TabOrder { get; set; }
        public bool HasTab { get; set; }
        public string SourceId { get; set; }
        public bool Enabled { get; set; }

        public ModuleManifest()
        {
            Id = "";
            Name = "";
            Version = "1.0.0";
            MinCoreVersion = "2.0.0";
            Description = "";
            Author = "Stocky";
            IconSvg = "<circle cx=\"12\" cy=\"12\" r=\"9\"/>";
            EntryDll = "module.dll";
            UiHtml = "ui.html";
            TabOrder = 50;
            HasTab = true;
            SourceId = "local";
            Enabled = true;
        }
    }

    public class QuickTileInfo
    {
        public string Id { get; set; }
        public string ModuleId { get; set; }
        public string Title { get; set; }
        public string StateText { get; set; }
        public string MetaText { get; set; }
        public string StyleClass { get; set; }   // "", "active", "active-rose"
        public string IconSvg { get; set; }
        public string ActionCmd { get; set; }
    }

    public class HotkeyDisplayInfo
    {
        public string Label { get; set; }
        public string HotkeyText { get; set; }
    }

    public class TelemetrySnapshot
    {
        public int CpuPct;
        public int CpuTemp;
        public int GpuPct;
        public int GpuTemp;
        public int VramPct;
        public int GpuW;
        public int RamPct;
        public float RamUsedGb;
        public float RamTotalGb;
        public int DiskPct;
        public float DisplayHz;
    }

    public class ModuleSourceConfig
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string RegistryUrl { get; set; }
        public string Token { get; set; }
        public bool Enabled { get; set; }
        public bool IsDefault { get; set; }
    }

    public class CatalogModuleEntry
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Version { get; set; }
        public string MinCoreVersion { get; set; }
        public string Description { get; set; }
        public string IconSvg { get; set; }
        public string DownloadUrl { get; set; }
        public string Sha256 { get; set; }
        public long SizeBytes { get; set; }
        public string SourceId { get; set; }
        public string SourceName { get; set; }
        public string Channel { get; set; }
    }

    public interface IModuleHost
    {
        string CoreVersion { get; }
        string DataDir { get; }
        AppSettings Settings { get; }
        SystemStatsProvider Stats { get; }
        Form HostForm { get; }
        string GetModuleDir(string moduleId);

        TelemetrySnapshot GetTelemetry();

        void PushModuleState(string moduleId, object statePayload);
        void PushModuleEvent(string moduleId, string eventName, object data);
        void PushToast(string message);
        void RequestFullStatePush();
        void RequestTrayRefresh();
        void RunOnUiThread(Action action);
        void OpenModuleTab(string moduleId);

        void RegisterSharedAction(string key, Action action);
        void InvokeSharedAction(string key);
        void RegisterSharedData(string key, Func<object> provider);
        object GetSharedData(string key);

        Dictionary<string, object> LoadModuleConfig(string moduleId);
        void SaveModuleConfig(string moduleId, Dictionary<string, object> config);
    }

    public interface IDeskLiteModule : IDisposable
    {
        string Id { get; }
        void Initialize(IModuleHost host);
        object GetState();
        List<QuickTileInfo> GetQuickTiles();
        string GetSidebarDotClass();
        List<HotkeyDisplayInfo> GetHotkeysSummary();
        void OnCommand(string cmd, Dictionary<string, object> payload);
        IEnumerable<ToolStripItem> BuildTrayItems();
        void OnTelemetryTick(TelemetrySnapshot stats);
        void OnFastTick();
        void OnSystemEvent(string eventName);
        bool HandleCliArgs(string[] args);
        bool IsBusyPreventingClose { get; }
    }
}

using System.Text.Json;
using System.IO;

namespace Lampa.Desktop.Models;

public sealed class AppSettings
{
    public string SubscriptionUrl { get; set; } = "";
    public string CorePath { get; set; } = "core\\sing-box.exe";
    public bool DesiredConnected { get; set; }
    public bool StartWithWindows { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;
    public bool KeepVpnCoreOnSleep { get; set; } = true;
    public bool UseTun { get; set; } = true;
    public int LocalHttpPort { get; set; } = 10809;
    public int ClashApiPort { get; set; } = 19090;
    // Пользовательские доменные правила для маршрутизации.
    // Добавляются поверх базового routing (выше catch-all).
    public List<string> CustomProxyDomains { get; set; } = [];
    public List<string> CustomDirectDomains { get; set; } = [];
    public DateTimeOffset? LastSubscriptionUpdate { get; set; }
    public string SubscriptionTitle { get; set; } = "";
    public long SubscriptionUpload { get; set; }
    public long SubscriptionDownload { get; set; }
    public long SubscriptionTotal { get; set; }
    public long SubscriptionExpire { get; set; }
    public int SubscriptionUpdateHours { get; set; } = 24;
    /// <summary>Increment when the worker subscription format or required User-Agent changes.</summary>
    public int SubscriptionSchemaVersion { get; set; }
    public DateTimeOffset? LastGeoUpdate { get; set; }
    public int GeoUpdateDays { get; set; } = 3;
    public string ProfileRouting { get; set; } = "";
    public string GeoIpUrl { get; set; } = "";
    public string GeoSiteUrl { get; set; } = "";
    public List<string> BypassApplications { get; set; } = [];
    /// <summary>
    /// false: checked apps go direct and everyone else follows the route.
    /// true: only checked apps enter the route; every other process goes direct.
    /// </summary>
    public bool AppsOnlyThroughVpn { get; set; }
    public int ActivePriority { get; set; }
    public List<ProxyProfile> Profiles { get; set; } = [];
    public int SelectedProfile { get; set; }
    public bool UseFullBlockList { get; set; } = true;
    /// <summary>
    /// true = всё в прокси кроме geoip:ru / сайтов только из РФ;
    /// false = в прокси только ru-blocked-all (старый split).
    /// </summary>
    public bool RouteExceptRussia { get; set; } = true;
    /// <summary>Enables P5+ routes intended for restricted white-list networks.</summary>
    public bool WhitelistMode { get; set; }
    /// <summary>Last urltest/selector leaf used while connected.</summary>
    public string LastProxyOutbound { get; set; } = "";
    public int AppUpdateDays { get; set; } = 7;
    public DateTimeOffset? LastAppUpdateCheck { get; set; }
    /// <summary>Last tray reminder that a downloaded installer is still waiting.</summary>
    public DateTimeOffset? LastUpdateReminder { get; set; }
    public string PendingUpdateVersion { get; set; } = "";
    public string PendingUpdateUrl { get; set; } = "";
    public long PendingUpdateSize { get; set; }
    public string PendingUpdateSha256 { get; set; } = "";
    public string PendingUpdateStatus { get; set; } = "";
    /// <summary>none | error | warn | info | debug. Default: warnings and errors.</summary>
    public string LogLevel { get; set; } = "warn";
    /// <summary>How long to keep rotated log files. Default three days.</summary>
    public int LogRetentionHours { get; set; } = 72;
    /// <summary>Write compact access history (host + outbound) while connected.</summary>
    public bool AccessLogEnabled { get; set; } = true;

    internal bool PersistRuntimeOnly { get; set; }
    internal static string? DataDirectoryOverride { get; set; }
    public static string DataDirectory => DataDirectoryOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lampa");
    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            var text = File.ReadAllText(SettingsPath);
            var settings = JsonSerializer.Deserialize<AppSettings>(text, JsonText.Indented) ?? new();
            if (settings.SubscriptionUpdateHours is < 6 or > 72) settings.SubscriptionUpdateHours = 24;
            if (settings.GeoUpdateDays is < 1 or > 7) settings.GeoUpdateDays = 3;
            if (settings.AppUpdateDays is < 3 or > 30) settings.AppUpdateDays = 7;
            if (settings.LogLevel is not ("none" or "error" or "warn" or "info" or "debug"))
                settings.LogLevel = "warn";
            if (settings.LogRetentionHours is not (1 or 6 or 24 or 72 or 168 or 720))
                settings.LogRetentionHours = 72;
            // Previous factory defaults were error + 7 days. Move existing
            // installs that never changed them onto warn + 3 days.
            if (settings.LogLevel == "error" && settings.LogRetentionHours == 168)
            {
                settings.LogLevel = "warn";
                settings.LogRetentionHours = 72;
            }
            // Режим маршрутизации больше не выбирается в интерфейсе.
            settings.UseFullBlockList = true;
            // Старые settings без ключа → новый режим по умолчанию.
            if (!text.Contains("\"RouteExceptRussia\"", StringComparison.Ordinal))
                settings.RouteExceptRussia = true;
            if (settings.CorePath.EndsWith("xray.exe", StringComparison.OrdinalIgnoreCase))
                settings.CorePath = "core\\sing-box.exe";
            if (settings.LocalHttpPort is <= 1024 or >= 65534) settings.LocalHttpPort = 10809;
            if (settings.ClashApiPort is <= 1024 or >= 65534) settings.ClashApiPort = 19090;
            return settings;
        }
        catch { return new(); }
    }

    public void Save()
    {
        // GUI and background host never replace the settings file concurrently.
        using var mutex = new Mutex(false, @"Local\" + Services.ConnectionHostProtocol.PipeName() + ".Settings");
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("Не удалось дождаться записи настроек");
            Directory.CreateDirectory(DataDirectory);
            AppSettings saved = this;
            if (PersistRuntimeOnly && File.Exists(SettingsPath))
            {
                saved = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonText.Indented) ?? this;
                saved.DesiredConnected = DesiredConnected;
                saved.ActivePriority = ActivePriority;
                saved.LastProxyOutbound = LastProxyOutbound;
                saved.LocalHttpPort = LocalHttpPort;
                saved.ClashApiPort = ClashApiPort;
            }
            var temporary = SettingsPath + $".{Environment.ProcessId}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(saved, JsonText.Indented));
            File.Move(temporary, SettingsPath, overwrite: true);
        }
        finally { if (acquired) mutex.ReleaseMutex(); }
    }
}

public sealed class ProxyProfile
{
    public string Name { get; set; } = "Сервер";
    public string Link { get; set; } = "";
    /// <summary>Original managed /auto/ configuration. It must stay intact: it contains balancers and routing.</summary>
    public string ConfigJson { get; set; } = "";
}

using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using GlintBox.Core.Config;

namespace GlintBox.Core.Windows;

public sealed class ProxyBackupSnapshot
{
    public int ProxyEnable { get; set; }
    public string? ProxyServer { get; set; }
    public string? ProxyOverride { get; set; }
    public string? GlintBoxAppliedServer { get; set; }
}

public sealed class SystemProxyManager
{
    private const string InternetSettingsKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;

    private readonly ConfigStore _store;

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    public SystemProxyManager(ConfigStore store)
    {
        _store = store;
    }

    public (bool Enabled, string? Server, string? Override) GetCurrentStatus()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKeyPath, false);
        if (key is null) return (false, null, null);

        var enable = Convert.ToInt32(key.GetValue("ProxyEnable", 0)) == 1;
        var server = key.GetValue("ProxyServer") as string;
        var over = key.GetValue("ProxyOverride") as string;
        return (enable, server, over);
    }

    public void Enable(int mixedPort, IEnumerable<string> bypassList)
    {
        var serverAddr = $"127.0.0.1:{mixedPort}";
        var bypassStr = string.Join(";", bypassList.Where(s => !string.IsNullOrWhiteSpace(s)));

        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKeyPath, true)
                        ?? Registry.CurrentUser.CreateSubKey(InternetSettingsKeyPath);

        if (!File.Exists(_store.ProxyBackupPath))
        {
            var currentEnable = Convert.ToInt32(key.GetValue("ProxyEnable", 0));
            var currentServer = key.GetValue("ProxyServer") as string;
            var currentOverride = key.GetValue("ProxyOverride") as string;

            // Avoid backing up our own leftover if an earlier crash left it
            var looksLikeOurOwn = currentEnable == 1 &&
                                  !string.IsNullOrEmpty(currentServer) &&
                                  currentServer.StartsWith("127.0.0.1:", StringComparison.Ordinal);

            var snapshot = new ProxyBackupSnapshot
            {
                ProxyEnable = looksLikeOurOwn ? 0 : currentEnable,
                ProxyServer = looksLikeOurOwn ? null : currentServer,
                ProxyOverride = looksLikeOurOwn ? null : currentOverride,
                GlintBoxAppliedServer = serverAddr
            };
            ConfigStore.WriteAtomic(_store.ProxyBackupPath, JsonSerializer.Serialize(snapshot, ConfigStore.JsonOptions));
        }

        key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        key.SetValue("ProxyServer", serverAddr, RegistryValueKind.String);
        key.SetValue("ProxyOverride", bypassStr, RegistryValueKind.String);
        NotifySystem();
    }

    public void DisableAndRestore()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKeyPath, true);
        if (key is null) return;

        if (File.Exists(_store.ProxyBackupPath))
        {
            try
            {
                var snap = JsonSerializer.Deserialize<ProxyBackupSnapshot>(
                    File.ReadAllText(_store.ProxyBackupPath), ConfigStore.JsonOptions);
                if (snap is not null)
                {
                    key.SetValue("ProxyEnable", snap.ProxyEnable, RegistryValueKind.DWord);
                    if (snap.ProxyServer is not null)
                        key.SetValue("ProxyServer", snap.ProxyServer, RegistryValueKind.String);
                    else
                        key.DeleteValue("ProxyServer", false);

                    if (snap.ProxyOverride is not null)
                        key.SetValue("ProxyOverride", snap.ProxyOverride, RegistryValueKind.String);
                    else
                        key.DeleteValue("ProxyOverride", false);
                }
            }
            catch
            {
                key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            }
            finally
            {
                try { File.Delete(_store.ProxyBackupPath); } catch { }
            }
        }
        else
        {
            var currentServer = key.GetValue("ProxyServer") as string;
            if (!string.IsNullOrEmpty(currentServer) && currentServer.StartsWith("127.0.0.1:", StringComparison.Ordinal))
            {
                key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            }
        }

        NotifySystem();
    }

    public bool RepairCrashLeftoverIfNeeded()
    {
        if (!File.Exists(_store.ProxyBackupPath)) return false;
        DisableAndRestore();
        return true;
    }

    private static void NotifySystem()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }
}

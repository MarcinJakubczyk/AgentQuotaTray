using Microsoft.Win32;

namespace AgentQuotaTray.Services;

public sealed class AutostartManager
{
    internal const string DefaultRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string ValueName = "AgentQuotaTray";
    internal const string LegacyValueName = "AntigravityQuotaTray";

    private readonly string _runSubKey;
    private readonly string? _processPath;

    public AutostartManager(string? runSubKey = null, string? processPath = null)
    {
        _runSubKey = string.IsNullOrWhiteSpace(runSubKey) ? DefaultRunSubKey : runSubKey;
        _processPath = processPath ?? Environment.ProcessPath;
    }

    public bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(_runSubKey, writable: false);
            var raw = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(raw);
        }
        catch
        {
            return false;
        }
    }

    public void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(_runSubKey, writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(_runSubKey, writable: true);
        if (key is null)
        {
            return;
        }

        key.DeleteValue(LegacyValueName, throwOnMissingValue: false);

        if (enabled)
        {
            if (!string.IsNullOrWhiteSpace(_processPath))
            {
                key.SetValue(ValueName, $"\"{_processPath}\"", RegistryValueKind.String);
            }
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}

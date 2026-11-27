using Microsoft.Win32;

namespace GammaApp;

internal readonly record struct StartupStatusInfo(bool IsEnabled, bool CanToggle, string StatusMessage);

internal static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "GammaPenisz";

    public static StartupStatusInfo Query()
    {
#if GAMMA_LOCAL_PREVIEW
        return new(false, false, "Windows startup registration is disabled in local preview builds.");
#else
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var command = runKey?.GetValue(ValueName) as string;
            var hasRunValue = !string.IsNullOrWhiteSpace(command);

            using var approvedKey = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath, writable: false);
            if (hasRunValue && approvedKey?.GetValue(ValueName) is byte[] { Length: >= 1 } approved && (approved[0] & 1) != 0)
            {
                return new(false, false, $"Enable {StudioWindow.AppName} in Windows Settings → Apps → Startup to allow it again.");
            }

            return new(hasRunValue, Environment.ProcessPath is not null, "");
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return new(false, false, "Windows startup controls are unavailable for this user account.");
        }
#endif
    }

    public static bool SetEnabled(bool enabled)
    {
#if GAMMA_LOCAL_PREVIEW
        _ = enabled;
        return false;
#else
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath)) return false;

        try
        {
            using var runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (runKey is null) return false;

            if (enabled)
            {
                runKey.SetValue(ValueName, $"\"{exePath}\" --startup", RegistryValueKind.String);
            }
            else
            {
                runKey.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
#endif
    }
}

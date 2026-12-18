using Microsoft.Win32;
using NetworkBeast.Core.Actions;

namespace NetworkBeast.Infrastructure.Windows;

/// <summary>
/// Opt-in "start with Windows" via the per-user Run key (HKCU, no admin). Fully reversible:
/// the prior value (or its absence) is captured and restored on failure.
/// </summary>
public sealed class StartupRegistrationAction(string exePath, string runKeyPath = StartupRegistrationAction.DefaultRunKey) : ISafeAction
{
    public const string DefaultRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "NetworkBeast";
    private const string AbsentMarker = "<absent>";

    public string Command => $"\"{exePath}\" --autostart";

    public ActionDescriptor Describe(bool desiredOn) => new()
    {
        Id = "startup",
        TitleKey = "Act.Startup.Title",
        ModificationsKey = "Act.Startup.Mods",
        ModificationArgs = [Command],
        ExpectedImpactKey = "Act.Startup.Impact",
        Risk = ActionRisk.Low,
        RequiresAdmin = false,
        CanRollback = true,
        ClaimsOptimization = false,
    };

    public bool PrerequisitesMet(out string reasonKey)
    {
        reasonKey = "";
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) { reasonKey = "Act.Prereq.ExeMissing"; return false; }
        return true;
    }

    public string CaptureState()
    {
        using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: false);
        return key?.GetValue(ValueName) as string ?? AbsentMarker;
    }

    public void Apply(bool desiredOn)
    {
        using var key = Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true);
        if (desiredOn) key.SetValue(ValueName, Command, RegistryValueKind.String);
        else if (key.GetValue(ValueName) is not null) key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    public bool Verify(bool desiredOn)
    {
        var state = CaptureState();
        return desiredOn ? state == Command : state == AbsentMarker;
    }

    public void Restore(string capturedState)
    {
        using var key = Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true);
        if (capturedState == AbsentMarker) key.DeleteValue(ValueName, throwOnMissingValue: false);
        else key.SetValue(ValueName, capturedState, RegistryValueKind.String);
    }
}

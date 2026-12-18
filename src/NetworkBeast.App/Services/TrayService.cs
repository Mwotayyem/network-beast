using System.Windows;
using NetworkBeast.Core.Localization;
using WinForms = System.Windows.Forms;

namespace NetworkBeast.App.Services;

/// <summary>Opt-in minimize-to-tray (off by default). The icon exists only while the option is enabled.</summary>
public sealed class TrayService : IDisposable
{
    private readonly Window _window;
    private readonly Func<bool> _enabled;
    private readonly Action _exit;
    private WinForms.NotifyIcon? _icon;

    public TrayService(Window window, Func<bool> enabled, Action exit)
    {
        _window = window; _enabled = enabled; _exit = exit;
        window.StateChanged += (_, _) =>
        {
            if (window.WindowState == WindowState.Minimized && _enabled()) HideToTray();
        };
    }

    private WinForms.NotifyIcon EnsureIcon()
    {
        if (_icon is not null) return _icon;
        System.Drawing.Icon? ico = null;
        try
        {
            var res = Application.GetResourceStream(new Uri("pack://application:,,,/NetworkBeast;component/Assets/networkbeast.ico"));
            if (res is not null) ico = new System.Drawing.Icon(res.Stream);
        }
        catch { /* fall back to default */ }
        _icon = new WinForms.NotifyIcon { Icon = ico ?? System.Drawing.SystemIcons.Application, Text = "NETWORK BEAST" };
        _icon.DoubleClick += (_, _) => Restore();
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(Localizer.Get("Tray.Open"), null, (_, _) => Restore());
        menu.Items.Add(Localizer.Get("Tray.Exit"), null, (_, _) => _exit());
        _icon.ContextMenuStrip = menu;
        return _icon;
    }

    public void HideToTray()
    {
        EnsureIcon().Visible = true;
        _window.Hide();
    }

    public void Restore()
    {
        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
        if (_icon is not null) _icon.Visible = false;
    }

    public void Notify(string title, string message)
    {
        if (_icon is { Visible: true } && !_window.IsVisible)
            _icon.ShowBalloonTip(4000, title, string.IsNullOrEmpty(message) ? " " : message, WinForms.ToolTipIcon.None);
    }

    public void Dispose()
    {
        if (_icon is null) return;
        _icon.Visible = false;
        _icon.Dispose();
        _icon = null;
    }
}

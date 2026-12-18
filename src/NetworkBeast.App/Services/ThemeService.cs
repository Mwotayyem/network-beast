using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using NetworkBeast.Core.Models;

namespace NetworkBeast.App.Services;

/// <summary>Swaps the palette dictionary at runtime and tints the Windows 11 title bar to match.</summary>
public static class ThemeService
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_CAPTION_COLOR = 35;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static AppTheme Current { get; private set; } = AppTheme.Dark;
    public static event Action? ThemeChanged;

    public static void Apply(AppTheme theme)
    {
        var dicts = Application.Current.Resources.MergedDictionaries;
        var uri = new Uri($"pack://application:,,,/NetworkBeast;component/Themes/{theme}.xaml", UriKind.Absolute);
        var palette = new ResourceDictionary { Source = uri };
        var existing = dicts.FirstOrDefault(d => d.Source is { } s && (s.OriginalString.EndsWith("Dark.xaml") || s.OriginalString.EndsWith("Light.xaml")));
        if (existing is not null) dicts[dicts.IndexOf(existing)] = palette;
        else dicts.Insert(0, palette);
        Current = theme;
        foreach (Window w in Application.Current.Windows) ApplyTitleBar(w);
        ThemeChanged?.Invoke();
    }

    public static void ApplyTitleBar(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = Current == AppTheme.Dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            if (Application.Current.TryFindResource("C.Window") is Color c)
            {
                int colorRef = c.R | (c.G << 8) | (c.B << 16); // COLORREF 0x00BBGGRR
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref colorRef, sizeof(int));
            }
        }
        catch (Exception) { /* cosmetic only; older Windows builds ignore these attributes */ }
    }

    public static Brush Brush(string key) => Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
}

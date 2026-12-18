using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using NetworkBeast.Core.Localization;

namespace NetworkBeast.App.Localization;

/// <summary>Binding source for XAML strings. Raises "Item[]" on language change so every binding refreshes in place.</summary>
public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();

    private Loc() => Localizer.LanguageChanged += () => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));

    public string this[string key] => Localizer.Get(key);

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Usage: Text="{l:Tr Nav.Overview}". Creates a live one-way binding to the current language.</summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class TrExtension : MarkupExtension
{
    public TrExtension() { }
    public TrExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]") { Source = Loc.Instance, Mode = BindingMode.OneWay };
        return binding.ProvideValue(serviceProvider);
    }
}

public static class Strings
{
    public static string L(string key) => Localizer.Get(key);
    public static string LF(string key, params string[] args) => Localizer.Format(key, args);
    public static FlowDirection Flow => Localizer.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
}

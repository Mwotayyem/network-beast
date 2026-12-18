using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NetworkBeast.App.ViewModels;
using NetworkBeast.Core.Localization;
using NetworkBeast.Core.Topology;

namespace NetworkBeast.App.Controls;

/// <summary>
/// Hosts the vector renderer (edges, particles, pulses) and real WPF buttons for nodes (focusable,
/// keyboard-activatable, screen-reader named). Layout is responsive and mirrored for Arabic.
/// </summary>
public partial class NetworkMapView : UserControl
{
    private NetworkMapViewModel? _vm;

    public NetworkMapView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Attach(e.NewValue as NetworkMapViewModel);
        SizeChanged += (_, _) => Relayout();
        IsVisibleChanged += (_, _) =>
        {
            if (_vm is not null) _vm.MapVisible = IsVisible;
            Renderer.UpdateTicking();
        };
        Localizer.LanguageChanged += Relayout;
        PreviewKeyDown += OnKey;
    }

    private void Attach(NetworkMapViewModel? vm)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = vm;
        if (vm is null) return;
        vm.PropertyChanged += OnVmChanged;
        Renderer.Attach(vm);
        Relayout();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(NetworkMapViewModel.StructureVersion):
                Relayout();
                break;
            case nameof(NetworkMapViewModel.RenderVersion):
                Renderer.InvalidateVisual();
                Renderer.UpdateTicking();
                break;
            case nameof(NetworkMapViewModel.Motion):
            case nameof(NetworkMapViewModel.HasRates):
                Renderer.UpdateTicking();
                break;
            case nameof(NetworkMapViewModel.Zoom):
                ZoomTransform.ScaleX = ZoomTransform.ScaleY = _vm!.Zoom;
                break;
        }
    }

    private void Relayout()
    {
        if (_vm is null) return;
        double w = Scroller.ViewportWidth > 0 ? Scroller.ViewportWidth : ActualWidth;
        double h = Scroller.ViewportHeight > 0 ? Scroller.ViewportHeight : ActualHeight;
        if (w <= 0 || h <= 0) return;
        Surface.Width = w;
        Surface.Height = h;
        var layout = MapLayout.Compute(_vm.Topology, w, h, Localizer.IsRightToLeft);
        foreach (var n in _vm.Nodes)
        {
            if (!layout.Positions.TryGetValue(n.Id, out var p)) continue;
            bool hop = n.Kind == NodeKind.Hop;
            bool dev = n.Kind == NodeKind.Device;
            n.Size = 2 * (hop ? layout.HopRadius : dev ? layout.DeviceRadius : layout.NodeRadius);
            // Hop labels never exceed the spacing to their neighbour; device labels are short and truncated.
            n.BoxWidth = hop ? Math.Clamp(layout.HopSpacing - 4, 40, 84) : dev ? 92 : Math.Clamp(w / (layout.Vertical ? 2.2 : 5.6), 104, 190);
            n.X = p.X;
            n.Y = p.Y;
        }
        Renderer.SetLayout(layout);
    }

    /// <summary>Arrow keys move selection along the chain; Escape clears. Tab/Enter/Space work natively.</summary>
    private void OnKey(object sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        if (e.Key == Key.Escape) { _vm.Select(null); e.Handled = true; return; }
        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
        var order = _vm.Nodes.Select(n => n.Id).ToList();
        if (order.Count == 0) return;
        int i = _vm.SelectedNode is { } s ? order.IndexOf(s.Id) : -1;
        bool rtl = Localizer.IsRightToLeft;
        bool forward = e.Key == Key.Down || (e.Key == Key.Right && !rtl) || (e.Key == Key.Left && rtl);
        i = forward ? Math.Min(order.Count - 1, i + 1) : Math.Max(0, i - 1);
        _vm.Select(order[i]);
        e.Handled = true;
    }
}

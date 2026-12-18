using System.Windows;
using System.Windows.Controls;

namespace NetworkBeast.App.Views;

public partial class OverviewView : UserControl
{
    public static readonly DependencyProperty CardColumnsProperty = DependencyProperty.Register(nameof(CardColumns), typeof(int), typeof(OverviewView), new PropertyMetadata(4));

    /// <summary>Metric card columns for the current width (cards stay readable on small windows).</summary>
    public int CardColumns { get => (int)GetValue(CardColumnsProperty); set => SetValue(CardColumnsProperty, value); }

    public OverviewView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Reflow();
    }

    /// <summary>Side panel moves under the map on narrow windows so the map keeps a readable width.</summary>
    private void Reflow()
    {
        bool narrow = ActualWidth < 1120;
        Grid.SetColumn(SidePanel, narrow ? 0 : 1);
        Grid.SetRow(SidePanel, narrow ? 1 : 0);
        SidePanel.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(12, 0, 0, 0);
        SideCol.Width = narrow ? new GridLength(0) : new GridLength(380);
        CardColumns = Math.Clamp((int)((ActualWidth - 48) / 270), 1, 4);
    }
}

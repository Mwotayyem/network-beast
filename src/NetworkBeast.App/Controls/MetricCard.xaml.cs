using System.Windows.Controls;

namespace NetworkBeast.App.Controls;

/// <summary>Displays a <see cref="ViewModels.MetricViewModel"/>: value, verdict word+icon, explanation on demand.</summary>
public partial class MetricCard : UserControl
{
    public MetricCard() => InitializeComponent();
}

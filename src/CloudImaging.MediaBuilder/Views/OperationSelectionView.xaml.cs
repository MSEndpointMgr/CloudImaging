using System.Windows.Controls;

namespace CloudImaging.MediaBuilder.Views;

/// <summary>
/// Home screen shown after sign-in. Hosted by
/// <see cref="MainWindow"/> via its content host.
/// </summary>
public partial class OperationSelectionView : UserControl
{
    /// <summary>Builds the view and loads its XAML.</summary>
    public OperationSelectionView()
    {
        InitializeComponent();
    }
}

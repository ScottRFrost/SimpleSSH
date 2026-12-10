using Avalonia.Controls;

namespace SimpleSSH.Views;

/// <summary>
/// View for configuring and controlling Local (-L), Remote (-R), and Dynamic SOCKS (-D) port forwards.
/// </summary>
public partial class PortForwardsView : UserControl
{
    public PortForwardsView()
    {
        InitializeComponent();
    }
}

using System.Windows;

namespace CloudJump.FixtureApp;

/// <summary>
/// The fixture window: a known, stable control tree with explicit
/// AutomationIds for end-to-end background-mode tests (no real user data,
/// no screen dependence). The ONLY behavior is that FixtureSubmit copies
/// FixtureInput's text into FixtureOutput. FixtureStatus stays a fixed
/// "Ready" anchor so tests always know the window initialized.
/// </summary>
public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        FixtureOutput.Text = FixtureInput.Text;
    }
}
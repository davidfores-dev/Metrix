using System.Windows;

namespace Metrix.App;

/// <summary>
/// Small prompt opened by clicking the CPU/GPU row while the HUD is unlocked (see
/// OverlayWindow.EditName) -- lets the user override the auto-detected name, or clear the
/// override to fall back to it.
/// </summary>
public partial class EditNameDialog : Window
{
    /// <summary>Null means "cleared" (go back to auto-detected); set only when DialogResult is true.</summary>
    public string? ResultText { get; private set; }

    public EditNameDialog(string title, string initialText)
    {
        InitializeComponent();

        TitleText.Text = title;
        NameTextBox.Text = initialText;
        Loaded += (_, _) =>
        {
            NameTextBox.Focus();
            NameTextBox.SelectAll();
        };
    }

    private void OnSaveClicked(object sender, RoutedEventArgs e)
    {
        var text = NameTextBox.Text.Trim();
        ResultText = text.Length > 0 ? text : null;
        DialogResult = true;
    }

    private void OnResetClicked(object sender, RoutedEventArgs e)
    {
        ResultText = null;
        DialogResult = true;
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}

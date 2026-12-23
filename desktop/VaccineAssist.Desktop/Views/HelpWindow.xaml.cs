using System.Windows;
using System.Windows.Input;
using VaccineAssist.Desktop.Common;
using VaccineAssist.Desktop.Help;

namespace VaccineAssist.Desktop.Views;

/// <summary>
/// The help dashboard (Will, 2026-12-22, MSG#2126). Shows
/// <see cref="HelpShortcuts.Sections"/> as columns. Esc closes it; the
/// Ctrl+/ toggle is handled by MainWindow (a global hotkey, so it also
/// works while this window has focus). Owns no state; MainWindow keeps the
/// single open instance.
/// </summary>
public partial class HelpWindow : Window
{
    public HelpWindow()
    {
        InitializeComponent();

        Title = HelpHotkey.WindowTitle;
        HeaderText.Text = HelpHotkey.HeaderText;
        HintText.Text = HelpHotkey.CloseHint;
        SectionsList.ItemsSource = HelpShortcuts.Sections;

        var clampedSize = WindowSizing.ClampToWorkArea(
            Width, Height,
            SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);
        Width = clampedSize.Width;
        Height = clampedSize.Height;
    }

    private void HelpWindow_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}

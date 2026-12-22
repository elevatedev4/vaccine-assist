using System.Collections.Generic;
using System.Windows;

namespace VaccineAssist.Desktop.Views;

/// <summary>Read-only list of the per-row detail lines behind the resend
/// confirmation dialog's "View details" link.</summary>
public partial class FaxResendDetailsWindow : Window
{
    public IReadOnlyList<string> Lines { get; }

    public FaxResendDetailsWindow(IReadOnlyList<string> lines)
    {
        Lines = lines;
        InitializeComponent();
        DataContext = this;
    }

    private void CloseButton_OnClick(object sender, RoutedEventArgs e) => Close();
}

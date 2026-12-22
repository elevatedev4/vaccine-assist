using System.Collections.Generic;
using System.Windows;
using VaccineAssist.Desktop.Fax;

namespace VaccineAssist.Desktop.Views;

/// <summary>
/// V-T65 R6 (Will, verbatim, 2026-09-29): "show an alert, allowing them to
/// continue and potentially send duplicates, cancel altogether, or only
/// send non-duplicates." FaxSendCoordinator.ConfirmResend (wired in
/// MainWindow.xaml.cs) constructs and ShowDialog()s this, then reads
/// Choice back — null means Will closed/cancelled without picking either
/// send option.
///
/// HQ MSG#2116: shows ONLY a count summary (FaxResendSummary.SummaryLines)
/// plus a "View details" link that opens FaxResendDetailsWindow — no
/// per-row detail in this dialog.
/// </summary>
public partial class FaxDuplicateConfirmWindow : Window
{
    private readonly FaxResendSummary _summary;

    public FaxDuplicateChoice? Choice { get; private set; }

    public string Heading { get; }

    public IReadOnlyList<string> SummaryLines { get; }

    public FaxDuplicateConfirmWindow(FaxResendSummary summary)
    {
        _summary = summary;
        InitializeComponent();

        SummaryLines = summary.SummaryLines();
        Heading = summary.HasDuplicates
            ? "This file may include vaccines already faxed"
            : "This file includes faxes that failed before";
        DataContext = this;

        // With nothing already sent there is no "only new rows" choice.
        if (!summary.HasDuplicates)
        {
            SendOnlyNewButton.Visibility = Visibility.Collapsed;
            SendAllButton.Content = "Send";
            SendAllButton.FontWeight = FontWeights.Bold;
        }
    }

    private void ViewDetailsLink_OnClick(object sender, RoutedEventArgs e)
    {
        new FaxResendDetailsWindow(_summary.DetailLines()) { Owner = this }.ShowDialog();
    }

    private void SendAllButton_OnClick(object sender, RoutedEventArgs e)
    {
        Choice = FaxDuplicateChoice.SendAll;
        Close();
    }

    private void SendOnlyNewButton_OnClick(object sender, RoutedEventArgs e)
    {
        Choice = FaxDuplicateChoice.SendOnlyNew;
        Close();
    }

    private void CancelButton_OnClick(object sender, RoutedEventArgs e)
    {
        Choice = null;
        Close();
    }
}

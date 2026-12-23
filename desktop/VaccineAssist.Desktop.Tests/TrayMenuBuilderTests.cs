using System.Linq;
using VaccineAssist.Desktop.Tray;
using Xunit;

namespace VaccineAssist.Desktop.Tests;

/// <summary>
/// Unit tests for TrayMenuBuilder.Build() — the pure description of the
/// tray icon's context menu. TrayIconController itself (the
/// System.Windows.Forms.NotifyIcon/ContextMenuStrip glue) isn't unit
/// tested, same reasoning as GlobalHotKey vs. HotKeyMessage: the OS-facing
/// wrapper is thin and untestable headlessly, so the actual menu
/// content/ordering logic lives here instead, where it can be.
///
/// V-T-single-nav Part 3 (2026-09-14): rewritten for the new menu shape —
/// the 8 shared nav items (Navigation/AppNavigationItems.cs) followed by
/// Open/Show Pioneer overlay/Sign out/Exit, replacing the old fixed
/// 4-item Open/MacroCodesHint/SignOut/Exit menu.
/// </summary>
public class TrayMenuBuilderTests
{
    [Fact]
    public void BuildsTheNavItemsFollowedByTheAppLevelRowsInOrder()
    {
        var items = TrayMenuBuilder.Build();

        var actions = items.Select(i => i.Action).ToArray();
        Assert.Equal(
            new[]
            {
                TrayMenuAction.Navigate,   // Schedule
                TrayMenuAction.Navigate,   // Ordering
                TrayMenuAction.DataEntry,  // Data entry
                TrayMenuAction.Navigate,   // Screener
                TrayMenuAction.Navigate,   // Lots
                TrayMenuAction.MacroCodes, // Macro codes
                TrayMenuAction.Navigate,   // Entry values
                TrayMenuAction.Navigate,   // Settings
                TrayMenuAction.Separator,
                TrayMenuAction.Open,
                TrayMenuAction.ToggleOverlay,
                TrayMenuAction.Separator,
                TrayMenuAction.FaxImportFile, // V-T65 R4 (2026-09-29): "Vaccines-Send PCP faxes" — opens the file-picker-plus-results window
                TrayMenuAction.FaxSettings,
                TrayMenuAction.FaxOpenFolder,
                TrayMenuAction.Separator,
                TrayMenuAction.BarcodeCheck, // Barcode check (2026-11-18): scan-and-check window
                TrayMenuAction.Separator,
                TrayMenuAction.Version, // version control (2026-10-18): Stable + testing versions submenu
                TrayMenuAction.Help, // Help (Ctrl+?) (2026-12-22): the help window
                TrayMenuAction.Separator,
                TrayMenuAction.SignOut,
                TrayMenuAction.Exit,
            },
            actions);
    }

    [Fact]
    public void DataEntryAndMacroCodesTextIncludeTheirHotkey()
    {
        var items = TrayMenuBuilder.Build();

        Assert.Contains(items, i => i.Text == "Data entry — Ctrl+NumPad7");
        Assert.Contains(items, i => i.Text == "Macro codes — Ctrl+Keypad 8");
    }

    [Fact]
    public void FaxRowIsLabeledVaccinesSendPcpFaxesPerVT65R4()
    {
        // Will, verbatim (V-T65 R4, 2026-09-29): "make the menu be called
        // 'Vaccines-Send PCP faxes'".
        var items = TrayMenuBuilder.Build();

        var faxRow = items.Single(i => i.Action == TrayMenuAction.FaxImportFile);
        Assert.Equal("Vaccines-Send PCP faxes", faxRow.Text);
    }

    [Fact]
    public void NavigateItemsCarryTheirCloudRelativePath()
    {
        var items = TrayMenuBuilder.Build();

        var schedule = items.Single(i => i.Text == "Schedule");
        Assert.Equal("/appointments", schedule.RelativePath);
        Assert.Equal(TrayMenuAction.Navigate, schedule.Action);
    }

    [Fact]
    public void OnlyTheToggleOverlayRowIsCheckable()
    {
        var items = TrayMenuBuilder.Build();

        foreach (var item in items)
        {
            Assert.Equal(item.Action == TrayMenuAction.ToggleOverlay, item.IsCheckable);
        }
    }

    [Fact]
    public void EveryNonSeparatorRowIsEnabled()
    {
        var items = TrayMenuBuilder.Build();

        foreach (var item in items.Where(i => i.Action != TrayMenuAction.Separator))
        {
            Assert.True(item.Enabled);
        }
    }

    [Fact]
    public void HasExactlyOneBarcodeCheckRow()
    {
        var items = TrayMenuBuilder.Build();

        var row = items.Single(i => i.Action == TrayMenuAction.BarcodeCheck);
        Assert.Equal("Barcode check", row.Text);
        Assert.True(row.Enabled);
        Assert.False(row.IsCheckable);
        Assert.Null(row.RelativePath);
    }

    [Fact]
    public void HasExactlyOneHelpRowShownAsCtrlQuestionMark()
    {
        var items = TrayMenuBuilder.Build();

        var row = items.Single(i => i.Action == TrayMenuAction.Help);
        Assert.Equal("Help (Ctrl+?)", row.Text);
        Assert.True(row.Enabled);
        Assert.False(row.IsCheckable);
        Assert.Null(row.RelativePath);
    }

    [Fact]
    public void HasExactlyOneVersionSubmenuRow()
    {
        var items = TrayMenuBuilder.Build();

        var version = items.Single(i => i.Action == TrayMenuAction.Version);
        Assert.Equal("Version", version.Text);
        Assert.True(version.Enabled);
        Assert.False(version.IsCheckable);
    }

    [Fact]
    public void VersionRowIsAParentNotAClickTarget()
    {
        // Its children (Stable + testing versions) raise the switch; the parent itself carries no route or checkbox.
        var version = TrayMenuBuilder.Build().Single(i => i.Action == TrayMenuAction.Version);
        Assert.Null(version.RelativePath);
        Assert.False(version.IsCheckable);
    }
}

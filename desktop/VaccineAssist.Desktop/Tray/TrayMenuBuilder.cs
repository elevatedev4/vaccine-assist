using System.Collections.Generic;
using VaccineAssist.Desktop.Help;
using VaccineAssist.Desktop.Navigation;

namespace VaccineAssist.Desktop.Tray;

/// <summary>What a tray context-menu item does when clicked — TrayIconController
/// maps each of these to the real action (navigate the main WebView2, open
/// a popup, restore the window, toggle the Pioneer overlay, sign out, or
/// exit) or, for Separator, to a plain ToolStripSeparator.</summary>
public enum TrayMenuAction
{
    Navigate,
    DataEntry,
    MacroCodes,
    Open,
    ToggleOverlay,
    SignOut,
    Exit,
    Separator,
    FaxSettings,
    FaxOpenFolder,
    FaxImportFile,

    /// <summary>"Barcode check" (Will, 2026-11-18) — opens the scan-and-check window.</summary>
    BarcodeCheck,

    /// <summary>The "Version" submenu (Stable + testing versions) — TrayIconController builds its children from Versioning/VersionMenuBuilder.</summary>
    Version,

    /// <summary>"Help (Ctrl+?)" (Will, 2026-12-22) — opens the help window, same as the hotkey.</summary>
    Help,
}

/// <summary>
/// One row of the tray icon's right-click menu. RelativePath is set only
/// for Navigate rows; IsCheckable only for ToggleOverlay (TrayIconController
/// reads the CURRENT "Show Pioneer overlay" setting separately to decide
/// that row's initial checked state — this descriptor only says the row
/// IS a checkbox, not whether it starts checked).
/// </summary>
public sealed record TrayMenuItemDescriptor(
    string Text,
    bool Enabled,
    TrayMenuAction Action,
    string? RelativePath = null,
    bool IsCheckable = false);

/// <summary>
/// Pure description of the tray icon's context menu (Will, 2026-09-13:
/// "have it be minimizable to the tray ... primarily interact with it
/// through hotkeys"), split out from TrayIconController so the menu's
/// shape/order/wording is unit-testable without touching
/// System.Windows.Forms.NotifyIcon/ContextMenuStrip at all — those can't
/// usefully be constructed in a headless xUnit run. TrayIconController is
/// the only production caller; it turns each descriptor into a real
/// ToolStripMenuItem/ToolStripSeparator and wires Click to the matching
/// action.
///
/// V-T-single-nav Part 3 (Will's brief, 2026-09-14): the menu is now built
/// from Navigation/AppNavigationItems.cs's shared 8-item list (Schedule/
/// Ordering/Data entry/Screener/Lots/Macro codes/Entry values/Settings —
/// same list the Pioneer overlay's click menu uses, see
/// Overlay/PioneerOverlayWindow.xaml.cs) followed by the app-level rows:
/// Open Vaccine Assist, Show Pioneer overlay (checkable), Sign out, Exit.
/// Replaces the old fixed 4-item Open/MacroCodesHint/SignOut/Exit menu —
/// "only show Ctrl+Keypad 8 ... 7 isn't working yet" no longer applies:
/// both hotkeys work now (V-T3 item 2 shipped), so both nav items carry
/// their real hotkey text inline, and neither is a disabled hint anymore.
/// </summary>
public static class TrayMenuBuilder
{
    public static IReadOnlyList<TrayMenuItemDescriptor> Build()
    {
        var items = new List<TrayMenuItemDescriptor>();

        foreach (var navItem in AppNavigationItems.Items)
        {
            var text = navItem.HotkeyText is { Length: > 0 } hotkey
                ? $"{navItem.Label} — {hotkey}"
                : navItem.Label;

            var action = navItem.Kind switch
            {
                NavItemKind.DataEntryPopup => TrayMenuAction.DataEntry,
                NavItemKind.MacroCodesPopup => TrayMenuAction.MacroCodes,
                _ => TrayMenuAction.Navigate,
            };

            // Every argument here is positional (in declared parameter
            // order) deliberately — mixing named and positional arguments
            // in a single call is fine in C# only in narrow cases, so
            // every TrayMenuItemDescriptor construction below just passes
            // all five positional slots explicitly instead.
            items.Add(new TrayMenuItemDescriptor(text, true, action, navItem.RelativePath, false));
        }

        items.Add(Separator);
        items.Add(new TrayMenuItemDescriptor("Open Vaccine Assist", true, TrayMenuAction.Open, null, false));
        items.Add(new TrayMenuItemDescriptor("Show Pioneer overlay", true, TrayMenuAction.ToggleOverlay, null, true));
        items.Add(Separator);
        // V-T65 R4 (Will's brief, verbatim, 2026-09-29): "make the menu be
        // called 'Vaccines-Send PCP faxes', have that open a dialogue
        // window where you can selec tht efile then push send then see
        // the results below." One row, opens ONE window (Views/
        // FaxSendWindow.xaml) that owns both the file picker and the
        // results grid — nothing sends until Send is pressed inside it
        // (see MainWindow.xaml.cs's ShowFaxSendWindow). Replaces the R3
        // "Vaccine faxes" row, which sent immediately on file pick with no
        // Send step and no visible file-rejection reason.
        items.Add(new TrayMenuItemDescriptor("Vaccines-Send PCP faxes", true, TrayMenuAction.FaxImportFile, null, false));
        items.Add(new TrayMenuItemDescriptor("Vaccine faxes — Settings", true, TrayMenuAction.FaxSettings, null, false));
        items.Add(new TrayMenuItemDescriptor("Open fax folder", true, TrayMenuAction.FaxOpenFolder, null, false));
        items.Add(Separator);
        // Barcode check (Will, 2026-11-18, HQ MSG#1555): "a simple page that
        // we can open from the menu" — a small scan-and-check window.
        items.Add(new TrayMenuItemDescriptor("Barcode check", true, TrayMenuAction.BarcodeCheck, null, false));
        items.Add(Separator);
        // Version control (Will, 2026-10-18): Stable is the default every
        // normal start; testing versions are only ever picked from here.
        items.Add(new TrayMenuItemDescriptor("Version", true, TrayMenuAction.Version, null, false));
        // Help (Will, 2026-12-22, MSG#2126): the Ctrl+/ help window, shown to users as Ctrl+?.
        items.Add(new TrayMenuItemDescriptor(HelpHotkey.MenuText, true, TrayMenuAction.Help, null, false));
        items.Add(Separator);
        items.Add(new TrayMenuItemDescriptor("Sign out", true, TrayMenuAction.SignOut, null, false));
        items.Add(new TrayMenuItemDescriptor("Exit", true, TrayMenuAction.Exit, null, false));

        return items;
    }

    private static TrayMenuItemDescriptor Separator { get; } = new("", true, TrayMenuAction.Separator);
}

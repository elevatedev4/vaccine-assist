using System.Collections.Generic;
using System.Linq;

namespace VaccineAssist.Desktop.Help;

/// <summary>
/// One line of a help column. A normal row has a <see cref="Key"/> (shown
/// in a key-cap on the right). A sub-heading (for example "COVID TESTING")
/// has a null Key and is drawn as bold text instead.
/// </summary>
public sealed record HelpEntry(string Label, string? Key = null)
{
    public bool IsSubHeading => Key is null;
}

/// <summary>One column of the help window: a heading and its lines in display order.</summary>
public sealed record HelpSection(string Title, IReadOnlyList<HelpEntry> Entries)
{
    /// <summary>Only the shortcut rows (sub-headings left out).</summary>
    public IEnumerable<HelpEntry> Rows => Entries.Where(e => !e.IsSubHeading);
}

/// <summary>
/// The single list that drives the help window (Will, 2026-12-22, MSG#2126:
/// "To start with, the dashboard will list the shortcuts the pharmacy
/// uses"). To add a help item, add a <see cref="HelpEntry"/> to a section
/// below, or add a new <see cref="HelpSection"/> (it becomes a new column).
/// Nothing else needs to change. Labels and keys are copied exactly from
/// Will's table; the "NCtrl+RMouse" he typed was a typo for Ctrl+RMouse.
/// </summary>
public static class HelpShortcuts
{
    public static IReadOnlyList<HelpSection> Sections { get; } = new List<HelpSection>
    {
        new("PATIENT PROFILE", new List<HelpEntry>
        {
            new("Last Patient", "Ctrl+Enter"),
            new("Eligibility Check", "Ctrl+Alt+E"),
            new("COVID TESTING"),
            new("PCR", "Ctrl+F9"),
            new("Rapid - Negative", "Ctrl+F11"),
            new("Rapid - Positive", "Ctrl+F12"),
        }),
        new("PRESCRIPTIONS", new List<HelpEntry>
        {
            new("Data entry", "Alt+F1"),
            new("Print queue", "Alt+F2"),
            new("Ready call queue", "Alt+F3"),
            new("Pre-check (RPh)", "Alt+F5"),
            new("Final check (RPh)", "Alt+F6"),
            new("Save/Process Script", "F12"),
            new("Cancel Rx", "Ctrl+Del"),
            new("Hold New Rx", "Ctrl+H"),
            new("Accept rejected primary", "Ctrl+Shift+A"),
        }),
        new("PATIENT MESSAGES", new List<HelpEntry>
        {
            new("Open Find RX", "Ctrl+F"),
            new("OOS Txt", "Ctrl+0"),
            new("Ready Txt (1 RX)", "Ctrl+1"),
            new("Ready Txt (2+ RX)", "Ctrl+2"),
            new("Ready Call Comment", "Ctrl+RMouse"),
            new("Remove *****", "Ctrl+LMouse"),
            new("7 Day Comment", "Ctrl+Shift+RMouse"),
        }),
        new("MED SYNC", new List<HelpEntry>
        {
            new("Sync text Comment", "Ctrl+Shift+S"),
            new("Process cycle", "Ctrl+Shift+P"),
            new("Next sync date", "Ctrl+Shift+N"),
            new("Change Cycle to No", "Ctrl+Alt+C"),
            new("Discontinue Rx", "Ctrl+Alt+D"),
        }),
        new("VACCINES", new List<HelpEntry>
        {
            new("Add New", "Ctrl+Keypad 2"),
            new("Print Record/Add PCP", "Ctrl+Keypad 3"),
            new("Change to Medicare", "Ctrl+M"),
            new("Change Record to R Arm", "Ctrl+Shift+R"),
            new("Fax Record", "Ctrl+Shift+F"),
            new("Complete Vax (RPh)", "Ctrl+Shift+D"),
        }),
    };
}

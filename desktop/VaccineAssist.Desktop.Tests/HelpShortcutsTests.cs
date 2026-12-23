using System.Linq;
using VaccineAssist.Desktop.Help;
using Xunit;

namespace VaccineAssist.Desktop.Tests;

/// <summary>
/// Pins the help window's content to Will's table (MSG#2126, 2026-12-22):
/// five sections in order, the row count of each, and a few exact rows.
/// </summary>
public class HelpShortcutsTests
{
    private static HelpSection Section(string title) =>
        HelpShortcuts.Sections.Single(s => s.Title == title);

    [Fact]
    public void HasTheFiveSectionsInOrder()
    {
        Assert.Equal(
            new[] { "PATIENT PROFILE", "PRESCRIPTIONS", "PATIENT MESSAGES", "MED SYNC", "VACCINES" },
            HelpShortcuts.Sections.Select(s => s.Title).ToArray());
    }

    [Theory]
    [InlineData("PATIENT PROFILE", 5)]
    [InlineData("PRESCRIPTIONS", 9)]
    [InlineData("PATIENT MESSAGES", 7)]
    [InlineData("MED SYNC", 5)]
    [InlineData("VACCINES", 6)]
    public void EachSectionHasTheTableRowCount(string title, int expectedRows)
    {
        Assert.Equal(expectedRows, Section(title).Rows.Count());
    }

    [Fact]
    public void CovidTestingIsASubHeadingInPatientProfileWithThreeRowsAfterIt()
    {
        var entries = Section("PATIENT PROFILE").Entries;

        var headingIndex = entries.ToList().FindIndex(e => e.IsSubHeading);
        Assert.Equal("COVID TESTING", entries[headingIndex].Label);
        Assert.Single(entries, e => e.IsSubHeading);
        Assert.Equal(
            new[] { "PCR", "Rapid - Negative", "Rapid - Positive" },
            entries.Skip(headingIndex + 1).Select(e => e.Label).ToArray());
        Assert.Equal(
            new[] { "Ctrl+F9", "Ctrl+F11", "Ctrl+F12" },
            entries.Skip(headingIndex + 1).Select(e => e.Key).ToArray());
    }

    [Theory]
    [InlineData("PATIENT PROFILE", "Last Patient", "Ctrl+Enter")]
    [InlineData("PATIENT PROFILE", "Eligibility Check", "Ctrl+Alt+E")]
    [InlineData("PRESCRIPTIONS", "Data entry", "Alt+F1")]
    [InlineData("PRESCRIPTIONS", "Save/Process Script", "F12")]
    [InlineData("PRESCRIPTIONS", "Accept rejected primary", "Ctrl+Shift+A")]
    [InlineData("PATIENT MESSAGES", "Ready Txt (2+ RX)", "Ctrl+2")]
    [InlineData("PATIENT MESSAGES", "Remove *****", "Ctrl+LMouse")]
    [InlineData("PATIENT MESSAGES", "7 Day Comment", "Ctrl+Shift+RMouse")]
    [InlineData("MED SYNC", "Sync text Comment", "Ctrl+Shift+S")]
    [InlineData("MED SYNC", "Discontinue Rx", "Ctrl+Alt+D")]
    [InlineData("VACCINES", "Add New", "Ctrl+Keypad 2")]
    [InlineData("VACCINES", "Complete Vax (RPh)", "Ctrl+Shift+D")]
    public void ExactRowsMatchTheTable(string title, string label, string key)
    {
        Assert.Contains(Section(title).Rows, r => r.Label == label && r.Key == key);
    }

    [Fact]
    public void ReadyCallCommentIsCtrlRMouseWithoutTheTypoedN()
    {
        // Will typed "NCtrl+RMouse"; the N was a typo.
        var row = Section("PATIENT MESSAGES").Rows.Single(r => r.Label == "Ready Call Comment");
        Assert.Equal("Ctrl+RMouse", row.Key);
    }

    [Fact]
    public void EveryRowHasALabelAndAKey()
    {
        foreach (var row in HelpShortcuts.Sections.SelectMany(s => s.Rows))
        {
            Assert.False(string.IsNullOrWhiteSpace(row.Label));
            Assert.False(string.IsNullOrWhiteSpace(row.Key));
        }
    }
}

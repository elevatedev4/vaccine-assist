using System;
using System.Collections.Generic;
using VaccineAssist.Desktop.Help;
using VaccineAssist.Desktop.Hotkeys;
using Xunit;

namespace VaccineAssist.Desktop.Tests;

/// <summary>
/// The help hotkey (Ctrl+/, shown as Ctrl+?): user-facing wording and the
/// registration-failure path (log it, never throw).
/// </summary>
public class HelpHotkeyTests
{
    [Fact]
    public void ShowsTheShortcutAsCtrlQuestionMark()
    {
        Assert.Equal("Ctrl+?", HelpHotkey.DisplayText);
        Assert.Equal("Help (Ctrl+?)", HelpHotkey.MenuText);
        Assert.Contains("Ctrl+?", HelpHotkey.WindowTitle);
        Assert.Equal("Help — Ctrl+?", HelpHotkey.HeaderText);
    }

    [Fact]
    public void UsesTheSlashKeyVirtualKeyCode()
    {
        Assert.Equal(0xBFu, GlobalHotKey.VK_OEM_2);
        Assert.NotEqual(GlobalHotKey.VK_OEM_2, GlobalHotKey.VK_NUMPAD2);
        Assert.NotEqual(GlobalHotKey.VK_OEM_2, GlobalHotKey.VK_NUMPAD7);
        Assert.NotEqual(GlobalHotKey.VK_OEM_2, GlobalHotKey.VK_NUMPAD8);
    }

    [Fact]
    public void SuccessfulRegistrationReturnsTrueAndLogsNothing()
    {
        var log = new List<string>();

        var ok = HelpHotkey.TryRegister(() => true, log.Add);

        Assert.True(ok);
        Assert.Empty(log);
    }

    [Fact]
    public void RegistrationRefusedByWindowsIsLoggedAndReturnsFalse()
    {
        var log = new List<string>();

        var ok = HelpHotkey.TryRegister(() => false, log.Add);

        Assert.False(ok);
        var line = Assert.Single(log);
        Assert.Contains("Ctrl+?", line);
        Assert.Contains("tray", line);
    }

    [Fact]
    public void RegistrationThatThrowsIsLoggedAndDoesNotPropagate()
    {
        var log = new List<string>();

        var ok = HelpHotkey.TryRegister(
            () => throw new InvalidOperationException("no native handle"),
            log.Add);

        Assert.False(ok);
        var line = Assert.Single(log);
        Assert.Contains("InvalidOperationException", line);
    }

    [Fact]
    public void ALoggerThatThrowsDoesNotBreakTheFailurePath()
    {
        var ok = HelpHotkey.TryRegister(() => false, _ => throw new InvalidOperationException("disk full"));

        Assert.False(ok);
    }
}

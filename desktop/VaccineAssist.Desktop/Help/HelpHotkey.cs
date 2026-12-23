using System;

namespace VaccineAssist.Desktop.Help;

/// <summary>
/// The help hotkey's wording and its registration rule (Will, 2026-12-22,
/// MSG#2126). The key is Ctrl+/ (the same physical key as Ctrl+?), and users
/// are shown it as "Ctrl+?" everywhere.
/// </summary>
public static class HelpHotkey
{
    /// <summary>How the shortcut is written for users.</summary>
    public const string DisplayText = "Ctrl+?";

    /// <summary>Tray menu row text.</summary>
    public const string MenuText = "Help (" + DisplayText + ")";

    /// <summary>Help window title.</summary>
    public const string WindowTitle = "Vaccine Assist — Help — " + DisplayText;

    /// <summary>Header shown at the top of the help window.</summary>
    public const string HeaderText = "Help — " + DisplayText;

    /// <summary>Small hint under the header.</summary>
    public const string CloseHint = "Press " + DisplayText + " or Esc to close.";

    /// <summary>
    /// Runs the registration and never throws. A false result (another app
    /// owns Ctrl+/) or an exception is written to the log, and the app
    /// carries on: the tray row still opens the help window.
    /// </summary>
    /// <param name="register">The real registration (GlobalHotKey.Register).</param>
    /// <param name="log">Where to write the failure line (AppFileLog.Log).</param>
    /// <returns>True when the hotkey is registered.</returns>
    public static bool TryRegister(Func<bool> register, Action<string> log)
    {
        try
        {
            if (register())
            {
                return true;
            }

            SafeLog(log, $"[Help] Could not register {DisplayText} (Ctrl+/); it may already be in use by another application. The tray menu row still opens Help.");
            return false;
        }
        catch (Exception ex)
        {
            SafeLog(log, $"[Help] Registering {DisplayText} (Ctrl+/) failed: {ex.GetType().Name}: {ex.Message}. The tray menu row still opens Help.");
            return false;
        }
    }

    private static void SafeLog(Action<string> log, string message)
    {
        try
        {
            log(message);
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}

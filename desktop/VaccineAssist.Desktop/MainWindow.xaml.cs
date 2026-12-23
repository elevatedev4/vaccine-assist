using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using VaccineAssist.Desktop.BarcodeCheck;
using VaccineAssist.Desktop.Common;
using VaccineAssist.Desktop.Fax;
using VaccineAssist.Desktop.FluPreference;
using VaccineAssist.Desktop.Help;
using VaccineAssist.Desktop.Hotkeys;
using VaccineAssist.Desktop.Logging;
using VaccineAssist.Desktop.Models;
using VaccineAssist.Desktop.Overlay;
using VaccineAssist.Desktop.PioneerEntryAutomation;
using VaccineAssist.Desktop.PioneerEntryAutomation.Sequencing;
using VaccineAssist.Desktop.Services;
using VaccineAssist.Desktop.Settings;
using VaccineAssist.Desktop.Tray;
using VaccineAssist.Desktop.Uia;
using VaccineAssist.Desktop.Versioning;
using VaccineAssist.Desktop.ViewModels;
using VaccineAssist.Desktop.Views;

namespace VaccineAssist.Desktop;

/// <summary>
/// Shell hosting the signed-in session — see MainWindow.xaml's own doc
/// comment for the V-T-single-nav change (one CloudPageView, full window,
/// no native TabControl). This class still owns everything that must
/// live for the WHOLE signed-in session regardless of which cloud route
/// is currently showing: the three global hotkeys (Ctrl+NumPad7 data
/// entry, Ctrl+Keypad 8 macro codes, Ctrl+Keypad 2 age-filtered macro
/// codes), the tray icon, the data-entry/macro-codes popups, and (new,
/// Part 4) the Pioneer overlay icon.
///
/// Also owns the V-T3 global hotkey (Ctrl+NumPad7): registered here
/// (not a standalone window) since MainWindow is the one window that
/// stays open for the whole signed-in session — the hotkey should work
/// no matter which cloud route is currently showing.
///
/// 2026-09-13: also owns a second, independent global hotkey — Ctrl+Keypad 8 —
/// for the macro-codes popup (Will's brief). Same reasoning for living on
/// MainWindow as the data-entry hotkey above; the two GlobalHotKey
/// instances are otherwise unrelated (distinct ids, distinct vk, distinct
/// popups) and neither's registration/lifecycle affects the other's.
///
/// 2026-09-25: also owns a third, independent global hotkey — originally
/// Ctrl+Keypad 4 — for the age-filtered macro-codes flow (Will's brief,
/// verbatim: "Add new hotkey Ctrl+Keypad 4 that shows a screen to enter
/// patient age, then shows the macro codes page filtered..."). Same
/// reasoning/independence as the other two; see ShowAgeMacroPrompt.
///
/// 2026-09-25 round 2 (Will, verbatim): "Fro the new ctrl+keypad 4 item,
/// make it ctrl+keypad 2 to start it and then it runs the macro at the
/// end with ctrl + keypad 5." Re-keyed same-day: this third hotkey is now
/// Ctrl+Keypad 2 (VK_NUMPAD2) instead of Ctrl+Keypad 4, and the synthetic
/// keypress it sends once a code is copied is now Ctrl+Keypad 5 instead
/// of Ctrl+Keypad 2 — see GlobalHotKey.VK_NUMPAD2's doc comment for why
/// Ctrl+NumPad2 is safe to register as a hotkey again despite the MSG893
/// history, and MacroCodesWindow's sendCtrlNumPad5OnClose for the
/// synthetic-keypress side.
///
/// 2026-09-13 (tray): also owns a TrayIconController for the whole
/// signed-in session, same "one instance, lives as long as this window
/// does" reasoning as the hotkeys — Will: "have it be minimizable to the
/// tray so that the user can access it when needed. They will primarily
/// interact with it through hotkeys, so they'll just run it and minimize
/// it immediately." Minimizing OR clicking the window's Close button
/// both hide this window to the tray instead of tearing it down (see
/// MainWindow_OnStateChanged/MainWindow_OnClosing) so the global hotkeys
/// above keep working while hidden; only the tray menu's Exit (or
/// Sign out, which needs a real close so App.xaml.cs can show a fresh
/// LoginWindow) sets _allowRealClose and lets the window actually close.
///
/// 2026-09-14 (Part 4): also owns a PioneerOverlayController for the same
/// "whole signed-in session, survives being hidden to the tray" lifetime —
/// see that class's own doc comment.
/// </summary>
public partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private readonly IAuthService _authService;
    private readonly IVaccineApiService _vaccineApiService;
    private readonly IClipboardService _clipboardService;
    private readonly IPioneerEntrySequence _pioneerEntrySequence;
    private readonly ILocalSettingsService _localSettingsService;
    private readonly AppSettings _settings;
    private readonly CloudPageView _cloudPageView;

    /// <summary>V-T53 (vaccine -> PCP fax): owns the daily-run/receipt-poll
    /// timers for the whole signed-in session — same lifetime pattern as
    /// _pioneerOverlayController (Start() on Loaded, Dispose() on Closed).</summary>
    private readonly FaxRunScheduler _faxRunScheduler;
    private readonly FaxRunOrchestrator _faxRunOrchestrator;
    private readonly IFaxCredentialStore _faxCredentialStore;
    private readonly HttpClient _faxHttpClient;

    /// <summary>V-T65 R5: the singleton send-queue/live-status/history
    /// service — see Services/FaxSendCoordinator's own doc comment. Every
    /// FaxSendViewModel ShowFaxSendWindow builds wraps this SAME instance,
    /// so state survives the window being closed and reopened.</summary>
    private readonly FaxSendCoordinator _faxSendCoordinator;

    /// <summary>At most one Fax settings window at a time — same
    /// re-activate-not-stack rule as _openMacroCodesPopup.</summary>
    private FaxSettingsWindow? _openFaxSettingsWindow;

    /// <summary>At most one Send PCP faxes window at a time (V-T65 R4) —
    /// same re-activate-not-stack rule as _openFaxSettingsWindow.</summary>
    private FaxSendWindow? _openFaxSendWindow;

    /// <summary>At most one Barcode check window at a time (Will,
    /// 2026-11-18) — re-activate-not-stack, like the fax windows above.</summary>
    private BarcodeCheckWindow? _openBarcodeCheckWindow;

    /// <summary>At most one Help window at a time (Will, 2026-12-22,
    /// MSG#2126). Ctrl+/ toggles it; the tray row opens or re-activates it.</summary>
    private HelpWindow? _openHelpWindow;

    /// <summary>The Ctrl+/ help hotkey (shown as Ctrl+?). Null/unregistered is fine: the tray row still works.</summary>
    private GlobalHotKey? _helpHotKey;

    /// <summary>
    /// BUG FIX (Will, 2026-09-14): null when TrayIconController's
    /// constructor (WinForms NotifyIcon + ContextMenuStrip) throws — e.g. a
    /// locked-down workstation where the shell notification area isn't
    /// available. Previously that exception was unguarded and would blow
    /// up MainWindow's own constructor, which (called from App.xaml.cs's
    /// StartSignInFlowAsync) meant the "Signing in…" splash's Close() line
    /// right after was never reached — the splash was left on screen
    /// forever with no window to replace it. Every use site below is
    /// null-guarded, and the minimize/close-to-tray behavior is skipped
    /// entirely when this is null (see MainWindow_OnStateChanged/
    /// MainWindow_OnClosing) — there'd be no tray icon to restore the
    /// window from, so hiding it would strand the user instead of merely
    /// losing a convenience feature.
    /// </summary>
    private readonly TrayIconController? _trayIconController;

    /// <summary>Version control: what the Version submenu in the tray and Pioneer overlay menus draws from (the running build + the remote testing-branch lookup).</summary>
    private readonly VersionMenuSource _versionMenuSource;
    private readonly VersionSwitchGuard _versionSwitchGuard = new();

    /// <summary>Part 4 — null if construction ever throws (belt-and-suspenders, same posture as _trayIconController above); a missing overlay just means no Pioneer icon, never a broken MainWindow.</summary>
    private readonly PioneerOverlayController? _pioneerOverlayController;

    private GlobalHotKey? _dataEntryHotKey;
    private GlobalHotKey? _macroCodesHotKey;
    private GlobalHotKey? _ageMacroHotKey;

    /// <summary>
    /// Set right before a REAL close is wanted (the tray menu's Exit, or
    /// Sign out) — otherwise MainWindow_OnClosing intercepts the window's
    /// Close button and redirects it to the tray instead. See those two
    /// handlers and TrayIcon_OnExitRequested/SignOutAndRaiseLoggedOutAsync.
    /// </summary>
    private bool _allowRealClose;

    /// <summary>
    /// The currently-open macro-codes popup, if any — same "at most one at
    /// a time, re-activate rather than stack" rule every popup in this
    /// class follows (see ShowMacroCodesPopup), and same reason MainWindow
    /// needs to explicitly close it on sign-out/window-close
    /// (MainWindow_OnClosed): it's not an owned window, so nothing else
    /// would clean it up.
    /// </summary>
    private MacroCodesWindow? _openMacroCodesPopup;

    /// <summary>
    /// 2026-09-25: the currently-open age-macro popup, if any — same
    /// "at most one at a time, re-activate rather than stack" rule as
    /// _openMacroCodesPopup above, but tracked separately (not sharing
    /// that field) so this new Ctrl+Keypad 2 flow (originally Ctrl+Keypad
    /// 4 — see the class doc comment's round-2 note) can't interfere with
    /// the existing Ctrl+Keypad 8 popup's own single-instance bookkeeping.
    /// Both fields can be non-null at the same time (a pharmacist could,
    /// in principle, have one of each open); MainWindow_OnClosed closes
    /// both explicitly on sign-out/window-close for the same reason
    /// _openMacroCodesPopup's doc comment gives.
    /// </summary>
    private MacroCodesWindow? _openAgeMacroPopup;

    /// <summary>
    /// True only while AgePromptWindow.ShowAndGetResult's modal ShowDialog
    /// is up (see ShowAgeMacroPrompt). ShowDialog runs its own nested
    /// message loop, which still dispatches this app's WM_HOTKEY messages
    /// — so a repeat Ctrl+Keypad 2 press WHILE the age prompt is already
    /// showing would otherwise re-enter ShowAgeMacroPrompt and stack a
    /// second AgePromptWindow on top of the first (_openAgeMacroPopup is
    /// still null at that point; it's only set once a code-copy flow
    /// actually opens a MacroCodesWindow). This flag closes that gap.
    /// </summary>
    private bool _ageMacroPromptShowing;

    /// <summary>
    /// V-T41 R5 (Will, 2026-09-29 8:15pm brief, item 3): the Ctrl+Keypad 7
    /// hotkey no longer opens DataEntryPopupWindow at all — it now mirrors
    /// the Ctrl+Keypad 2 flow (age prompt, then the same age-filtered
    /// macro-codes picker) and runs this app's own PioneerEntryAutomation
    /// against whatever product is picked, instead of the Ctrl+Keypad 2
    /// flow's synthetic Ctrl+NumPad5 keypress. Tracked separately from
    /// _openAgeMacroPopup (same "at most one instance, re-activate rather
    /// than stack" rule, but a distinct field so the two flows' hotkeys
    /// can never interfere with each other's single-instance bookkeeping).
    /// </summary>
    private MacroCodesWindow? _openVaccineEntryMacroPopup;

    /// <summary>Same re-entrancy guard as _ageMacroPromptShowing, for the
    /// Ctrl+Keypad 7 flow's own AgePromptWindow.ShowAndGetResult call.</summary>
    private bool _vaccineEntryAgePromptShowing;

    /// <summary>True while ShowDataEntryPopup is starting the Ctrl+Keypad 7 flow (the age prompt is a nested modal loop, so a repeat hotkey press re-enters).</summary>
    private bool _dataEntryFlowStarting;

    /// <summary>
    /// Non-null for the whole life of an active Ctrl+Keypad 7
    /// PioneerEntryAutomation run — the entry-status overlay's X button
    /// (PioneerOverlayController.EntryStatusCancelRequested -&gt;
    /// CancelVaccineEntryRun) cancels THIS token. Null whenever no run is
    /// in flight (also used as the "is a run currently active" guard by
    /// ShowDataEntryPopup, so a repeat Ctrl+Keypad 7 press mid-run doesn't
    /// start a second overlapping one).
    /// </summary>
    private CancellationTokenSource? _vaccineEntryCts;

    /// <summary>
    /// Testing version "flu-preferred": true from the moment a macro is
    /// picked until the automation run actually starts - covers the flu
    /// preference lookup + dialog, so a repeat Ctrl+Keypad 7 press in that
    /// window is ignored just like it is mid-run (see ShowDataEntryPopup).
    /// </summary>
    private bool _vaccineEntryPreRunPending;

    /// <summary>The open flu-preference dialog, if any - closed with the rest of this window's popups (MainWindow_OnClosed) so it can't outlive sign-out/exit.</summary>
    private FluPreferenceWindow? _openFluPreferenceWindow;

    /// <summary>The most recent step name LogVaccineEntryStep parsed out of
    /// a "[StepName] ..." log line for the run _vaccineEntryCts is tracking
    /// — used only to name the step in the "Halted by user at step ..." log
    /// line when cancellation is observed BETWEEN steps (PioneerEntrySequenceRunner's
    /// own cancellationToken.ThrowIfCancellationRequested() check, which
    /// throws out of RunAsync entirely rather than returning a normal
    /// per-step failure).</summary>
    private string? _vaccineEntryCurrentStepName;

    /// <summary>Process-unique id for RegisterHotKey — arbitrary but must not collide with another hotkey id this process registers.</summary>
    private const int DataEntryHotKeyId = 1;

    /// <summary>Process-unique id for the Ctrl+Keypad 8 macro-codes hotkey's RegisterHotKey call — must differ from DataEntryHotKeyId (the only other id this process registers).</summary>
    private const int MacroCodesHotKeyId = 2;

    /// <summary>Process-unique id for the Ctrl+Keypad 2 age-macro hotkey's RegisterHotKey call (originally Ctrl+Keypad 4 — re-keyed 2026-09-25 round 2) — must differ from DataEntryHotKeyId/MacroCodesHotKeyId (the only other ids this process registers).</summary>
    private const int AgeMacroHotKeyId = 3;

    /// <summary>Process-unique id for the Ctrl+/ help hotkey (shown to users as Ctrl+?) — must differ from the three ids above.</summary>
    private const int HelpHotKeyId = 4;

    /// <param name="cloudPageView">
    /// A freshly-constructed, NOT-yet-initialized CloudPageView (see its
    /// autoInitializeOnLoad: false constructor argument) — App.xaml.cs's
    /// ShowMainWindowAndInitializeAsync hosts it here and calls Show() on
    /// THIS window BEFORE running WebView2 init/the cloud sign-in handoff,
    /// not after (ORDERING FIX, Will's app.log, 2026-09-16: a WPF WebView2
    /// control can't create its CoreWebView2Controller until it has a
    /// parent HWND, i.e. until the window hosting it has actually been
    /// shown — see that method's own doc comment for the full diagnosis).
    /// MainWindow itself never creates its own CloudPageView — it just
    /// hosts the one it's handed, blank at first, then showing "/" once
    /// App.xaml.cs's init+handoff finishes.
    /// </param>
    public MainWindow(
        IAuthService authService,
        IVaccineApiService vaccineApiService,
        IClipboardService clipboardService,
        IPioneerEntrySequence pioneerEntrySequence,
        CloudPageView cloudPageView,
        ILocalSettingsService localSettingsService,
        AppSettings settings,
        FaxRunScheduler faxRunScheduler,
        FaxRunOrchestrator faxRunOrchestrator,
        IFaxCredentialStore faxCredentialStore,
        HttpClient faxHttpClient,
        FaxSendCoordinator faxSendCoordinator)
    {
        _authService = authService;
        _vaccineApiService = vaccineApiService;
        _clipboardService = clipboardService;
        _pioneerEntrySequence = pioneerEntrySequence;
        _cloudPageView = cloudPageView;
        _localSettingsService = localSettingsService;
        _settings = settings;
        _faxRunScheduler = faxRunScheduler;
        _faxRunOrchestrator = faxRunOrchestrator;
        _faxCredentialStore = faxCredentialStore;
        _faxHttpClient = faxHttpClient;
        _faxSendCoordinator = faxSendCoordinator;
        // V-T65 R6 (Will, verbatim, 2026-09-29): "show an alert, allowing
        // them to continue and potentially send duplicates, cancel
        // altogether, or only send non-duplicates" — the coordinator can't
        // show a real WPF Window itself, so MainWindow supplies this.
        _faxSendCoordinator.ConfirmDuplicates = ShowFaxDuplicateConfirmDialog;
        // Topmost, task-modal, default No (VersionDialogs) — a possible
        // duplicate fax must never be one Enter away or hidden behind PioneerRx.
        _faxSendCoordinator.ConfirmRetryNeverConfirmed = () =>
            VersionDialogs.Confirm("Notifyre never confirmed this fax. Send it again?", VersionDialogs.Caption);

        InitializeComponent();

        // Version control (Will, 2026-10-18): title + orange strip say
        // which version this is; stable (and any unstamped build) keeps the
        // plain "Vaccine Assist" title and no strip.
        var buildInfo = BuildInfo.Current;
        Title = buildInfo.WindowTitle;
        if (buildInfo.IsTesting)
        {
            TestingBannerText.Text = $"TESTING VERSION: {buildInfo.Slug} — not the stable app. Use the tray menu > Version to go back to Stable.";
            TestingBanner.Visibility = Visibility.Visible;
        }

        _versionMenuSource = new VersionMenuSource(
            buildInfo,
            new TestingVersionCatalog(ct => GitRemoteLister.RunAsync(PrimaryCheckoutLocator.ResolveForCurrentProcess(), ct)));
        // No startup lookup on purpose: `git ls-remote` can trigger Git
        // Credential Manager prompts, so it only runs when a Version menu opens.

        // 2026-09-25 (Will, verbatim: "make sure the widths of all the
        // screens are enough ... it wasn't wide enough. It was maing the
        // tables all cramped"): clamp the XAML's larger 1600x900 default
        // DOWN to this monitor's actual work area (minus a 40px margin,
        // same convention as Views/MacroCodesWindow.xaml.cs) so a smaller
        // screen never gets an oversized, off-screen window. Must run
        // before Show() — App.xaml.cs's ShowMainWindowAndInitializeAsync
        // calls Show() right after constructing this window — so
        // WindowStartupLocation="CenterScreen" still centers against the
        // clamped size. SystemParameters.WorkArea is always the PRIMARY
        // monitor's work area (same existing limitation MacroCodesWindow
        // already has) — fine here since this is the app's one main
        // window, always opened on the primary display.
        var clampedSize = WindowSizing.ClampToWorkArea(
            Width, Height,
            SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);
        Width = clampedSize.Width;
        Height = clampedSize.Height;

        // Reviewer fix (2026-09-25): MinWidth/MinHeight are hard floors in
        // WPF — ClampToWorkArea above only touches the default Width/
        // Height, so without this a MinWidth of 1100 would still force the
        // window past a smaller work area (e.g. 1024x768 over RDP/Citrix:
        // clampedSize.Width is 984, but MinWidth stayed 1100 and won). Pin
        // the minimums down to the clamped size too, never below
        // WindowSizing's absolute usability floor.
        var clampedMinSize = WindowSizing.ClampMinimums(MinWidth, MinHeight, clampedSize.Width, clampedSize.Height);
        MinWidth = clampedMinSize.MinWidth;
        MinHeight = clampedMinSize.MinHeight;

        MainContent.Content = _cloudPageView;

        try
        {
            var trayIconController = new TrayIconController(_settings.ShowPioneerOverlay, _versionMenuSource, _settings.PreferredCovidAdult);
            trayIconController.PreferredCovidAdultChosen += (_, choice) => SetPreferredCovidAdult(choice);
            trayIconController.OpenRequested += (_, _) => RestoreFromTray();
            trayIconController.SignOutRequested += async (_, _) => await SignOutAndRaiseLoggedOutAsync();
            trayIconController.ExitRequested += (_, _) => ExitApplication();
            trayIconController.DataEntryRequested += (_, _) => ShowDataEntryPopup();
            trayIconController.MacroCodesRequested += (_, _) => ShowMacroCodesPopup();
            trayIconController.NavigationRequested += (_, path) => NavigateTo(path);
            trayIconController.ShowOverlayToggled += (_, isChecked) => SetShowPioneerOverlay(isChecked);
            trayIconController.FaxSettingsRequested += (_, _) => ShowFaxSettings();
            trayIconController.FaxOpenFolderRequested += (_, _) => OpenFaxFolder();
            trayIconController.FaxImportFileRequested += (_, _) => ShowFaxSendWindow();
            trayIconController.VersionSwitchRequested += (_, versionRef) => SwitchVersion(versionRef);
            trayIconController.BarcodeCheckRequested += (_, _) => ShowBarcodeCheckWindow();
            trayIconController.HelpRequested += (_, _) => ShowHelpWindow(toggle: false);
            // V-T65 R5 (Will, verbatim: "allow the app to work from the
            // background to send faxes ... make sure the status is
            // displayed correctly") — tray tooltip reflects the
            // coordinator's live in-process count regardless of whether
            // FaxSendWindow is open; seeded once here in case a run was
            // already in flight the moment this MainWindow was built
            // (a fresh sign-in with a previous session's faxes still
            // resolving would otherwise show nothing until the next tick).
            _faxSendCoordinator.InProcessCountChanged += (_, _) =>
                trayIconController.UpdateFaxTooltip(_faxSendCoordinator.InProcessCount);
            trayIconController.UpdateFaxTooltip(_faxSendCoordinator.InProcessCount);
            _trayIconController = trayIconController;
        }
        catch (Exception ex)
        {
            // See _trayIconController's doc comment — MainWindow must still
            // open (with no tray icon/minimize-to-tray) rather than fail.
            AppFileLog.LogException("MainWindow.TrayIconController", ex);
            _trayIconController = null;
        }

        try
        {
            var pioneerOverlayController = new PioneerOverlayController(
                navigateTo: NavigateTo,
                showDataEntryPopup: ShowDataEntryPopup,
                showMacroCodesPopup: ShowMacroCodesPopup,
                exit: ExitApplication,
                settings: _settings,
                versions: _versionMenuSource,
                showBarcodeCheck: ShowBarcodeCheckWindow);
            pioneerOverlayController.VersionSwitchRequested += (_, versionRef) => SwitchVersion(versionRef);
            // V-T41 R5 (item 4): the entry-status panel's X button.
            pioneerOverlayController.EntryStatusCancelRequested += (_, _) => CancelVaccineEntryRun();
            _pioneerOverlayController = pioneerOverlayController;
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.PioneerOverlayController", ex);
            _pioneerOverlayController = null;
        }

        SourceInitialized += MainWindow_OnSourceInitialized;
        Loaded += MainWindow_OnLoaded;
        Closed += MainWindow_OnClosed;
        Closing += MainWindow_OnClosing;
        StateChanged += MainWindow_OnStateChanged;
    }

    /// <summary>Raised after a successful sign-out — App.xaml.cs shows a
    /// fresh LoginWindow and closes this one.</summary>
    public event EventHandler? LoggedOut;

    /// <summary>
    /// Part 2/3 (Will's brief): restores this window from the tray if
    /// hidden, brings it to front, and navigates the single WebView2 to a
    /// cloud route — shared by the tray menu's nav items and the Pioneer
    /// overlay icon's menu (both raise the same relative path; see
    /// Navigation/AppNavigationItems.cs).
    /// </summary>
    public void NavigateTo(string relativePath)
    {
        RestoreFromTray();
        _cloudPageView.NavigateToPath(relativePath);
    }

    /// <summary>
    /// Part 3's checkable "Show Pioneer overlay" tray row — persists the
    /// new state to settings.json immediately (same "settings changes
    /// save right away" convention as everywhere else in this app) and
    /// lets PioneerOverlayController's own next ~250ms tick pick up the
    /// change (it reads _settings.ShowPioneerOverlay directly, so no
    /// separate notification is needed).
    /// </summary>
    private void SetShowPioneerOverlay(bool isChecked)
    {
        _settings.ShowPioneerOverlay = isChecked;
        try
        {
            _localSettingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.SetShowPioneerOverlay", ex);
        }
    }

    /// <summary>Tray menu: the COVID vaccine the C hotkey picks for patients 12 and older ("pfizer" = Comirnaty, or "moderna"). Saved to settings.json; the next picker opened uses it.</summary>
    private void SetPreferredCovidAdult(string choice)
    {
        var normalized = string.Equals(choice, Flu2HotkeyPlan.AdultModerna, StringComparison.OrdinalIgnoreCase)
            ? Flu2HotkeyPlan.AdultModerna
            : Flu2HotkeyPlan.AdultPfizer;
        _settings.PreferredCovidAdult = normalized;
        AppFileLog.Log($"[Settings] preferred COVID (12+) set to {normalized}");
        try
        {
            _localSettingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.SetPreferredCovidAdult", ex);
        }
    }

    /// <summary>
    /// Registers Ctrl+NumPad7 once this window has a native handle. A
    /// failed registration (e.g. another app already owns that
    /// combination) is surfaced once via a status-bar-free MessageBox
    /// rather than silently doing nothing — a hotkey that looks
    /// registered but never fires would be a confusing "the headline
    /// feature just doesn't work" bug report.
    /// </summary>
    private void MainWindow_OnSourceInitialized(object? sender, EventArgs e)
    {
        _dataEntryHotKey = new GlobalHotKey(this, DataEntryHotKeyId);
        _dataEntryHotKey.Pressed += (_, _) => ShowDataEntryPopup();

        var registered = _dataEntryHotKey.Register();
        if (!registered)
        {
            MessageBox.Show(
                this,
                "Couldn't register the Ctrl+NumPad7 data-entry hotkey — it may already be in use by another application. " +
                "You can still open the popup from the tray menu or the Pioneer overlay icon.",
                "Vaccine Assist",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        // 2026-09-13: Ctrl+Keypad 8 macro-codes popup — a second, independent
        // GlobalHotKey instance (distinct id, distinct vk) registered the
        // exact same way as the data-entry hotkey above, right down to the
        // failure handling (a one-time MessageBox; the popup just isn't
        // reachable via the hotkey if this fails — the tray menu/overlay
        // icon still open it). Registration is independent of window
        // visibility, so this keeps working even after the window is
        // hidden to the tray.
        _macroCodesHotKey = new GlobalHotKey(this, MacroCodesHotKeyId, GlobalHotKey.VK_NUMPAD8);
        _macroCodesHotKey.Pressed += (_, _) => ShowMacroCodesPopup();

        var macroCodesRegistered = _macroCodesHotKey.Register();
        if (!macroCodesRegistered)
        {
            MessageBox.Show(
                this,
                "Couldn't register the Ctrl+Keypad 8 macro-codes hotkey — it may already be in use by another application.",
                "Vaccine Assist",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        // 2026-09-25: age-macro flow — a third, independent GlobalHotKey
        // instance (distinct id, distinct vk), same registration/
        // failure-handling pattern as the two above. Round 2 (Will,
        // verbatim, same day): "Fro the new ctrl+keypad 4 item, make it
        // ctrl+keypad 2 to start it" — re-keyed from VK_NUMPAD4 to
        // VK_NUMPAD2 before this ever shipped; see GlobalHotKey.VK_NUMPAD2's
        // doc comment for why Ctrl+NumPad2 is safe to register again
        // despite the MSG893 history.
        _ageMacroHotKey = new GlobalHotKey(this, AgeMacroHotKeyId, GlobalHotKey.VK_NUMPAD2);
        _ageMacroHotKey.Pressed += (_, _) => ShowAgeMacroPrompt();

        var ageMacroRegistered = _ageMacroHotKey.Register();
        if (!ageMacroRegistered)
        {
            MessageBox.Show(
                this,
                "Couldn't register the Ctrl+Keypad 2 age-macro hotkey — it may already be in use by another application.",
                "Vaccine Assist",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        // 2026-12-22 (Will, MSG#2126): Ctrl+/ (shown as Ctrl+?) toggles the
        // Help window. Unlike the hotkeys above, a failed registration is
        // only logged (no MessageBox): the tray row "Help (Ctrl+?)" still
        // opens it, and nothing here may ever stop the app starting.
        try
        {
            _helpHotKey = new GlobalHotKey(this, HelpHotKeyId, GlobalHotKey.VK_OEM_2);
            _helpHotKey.Pressed += (_, _) => ToggleHelpWindow();
            HelpHotkey.TryRegister(_helpHotKey.Register, AppFileLog.Log);
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.HelpHotKey", ex);
        }
    }

    /// <summary>
    /// Will, 2026-09-13: "Minimize this window — it stays in the tray."
    /// Minimizing hides the window to the tray instead of leaving a
    /// minimized entry in the taskbar; the global hotkeys above keep
    /// working regardless (they don't depend on window visibility at
    /// all), which is the whole point — "they'll primarily interact with
    /// it through hotkeys, so they'll just run it and minimize it
    /// immediately."
    /// </summary>
    private void MainWindow_OnStateChanged(object? sender, EventArgs e)
    {
        // No tray icon to restore from if TrayIconController failed to
        // construct (see its field doc comment) — a normal minimize is
        // safer than hiding to a tray the user can never bring back.
        if (WindowState == WindowState.Minimized && _trayIconController is not null)
        {
            HideToTray();
        }
    }

    /// <summary>
    /// Will, 2026-09-13: "Minimizing the window or clicking Close sends it
    /// to the tray (window hidden, app keeps running so the global
    /// hotkeys keep working); ... Exit truly exits." Intercepts the
    /// window chrome's Close button (and Alt+F4) and redirects to the
    /// tray UNLESS _allowRealClose was set first (the tray menu's Exit,
    /// or Sign out — see TrayIcon_OnExitRequested/
    /// SignOutAndRaiseLoggedOutAsync), in which case this lets the close
    /// proceed normally into MainWindow_OnClosed's cleanup.
    /// </summary>
    private void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        // Same "no tray icon to restore from" reasoning as
        // MainWindow_OnStateChanged above — without a tray, redirecting a
        // real close to Hide() would strand the user with no visible
        // window and no way to bring it back, so let the close (and the
        // resulting Shutdown in MainWindow_OnClosed) proceed instead.
        if (_allowRealClose || _trayIconController is null)
        {
            return;
        }

        e.Cancel = true;
        HideToTray();
    }

    private void HideToTray()
    {
        Hide();
        if (WindowState == WindowState.Minimized)
        {
            // Reset to Normal WHILE hidden so RestoreFromTray doesn't
            // bring back a still-minimized window later.
            WindowState = WindowState.Normal;
        }
    }

    /// <summary>A second launch of the app asked this instance to come to the front.</summary>
    public void ActivateFromAnotherLaunch() => RestoreFromTray();

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>Tray menu's Exit — the one path that actually terminates
    /// the process. Closes this window first (with _allowRealClose set,
    /// so MainWindow_OnClosing lets it through and MainWindow_OnClosed's
    /// full cleanup — hotkeys, popups, the tray icon itself — runs) and
    /// then explicitly shuts the Application down: App.xaml's
    /// ShutdownMode="OnExplicitShutdown" means closing this window alone
    /// would NOT end the process on its own.</summary>
    private void ExitApplication()
    {
        _allowRealClose = true;
        Close();
        Application.Current.Shutdown();
    }

    /// <summary>An entry run is active, or a picked macro is still going through the flu-preference prompt.</summary>
    private bool IsVaccineEntryBusy() => _vaccineEntryCts is not null || _vaccineEntryPreRunPending;

    /// <summary>
    /// Version control (Will, 2026-10-18): a Version submenu row was picked
    /// (tray or Pioneer overlay menu). Confirms, starts the launcher
    /// detached (update-and-run.ps1 -Ref ... -WaitForPid this-process), then
    /// shuts down through the normal Exit path (hotkeys, tray icon, mutex).
    /// The choice is never persisted: the desktop shortcut always opens
    /// Stable. A failure to start the launcher leaves this app running.
    /// </summary>
    private void SwitchVersion(string versionRef)
    {
        // No silent path: every early return below shows a message box in
        // front of everything (VersionDialogs) and logs the reason.
        var current = BuildInfo.Current;
        AppFileLog.Log($"[Version] switch requested: '{versionRef}' (running {current.Describe()})");

        // A confirm box from an earlier click is already on screen (topmost,
        // task-modal): ignore this click instead of stacking a second box.
        if (!_versionSwitchGuard.TryEnter())
        {
            AppFileLog.Log($"[Version] switch to '{versionRef}' ignored: another switch is already in progress");
            return;
        }

        try
        {
            var primaryRoot = PrimaryCheckoutLocator.ResolveForCurrentProcess();
            var plan = VersionSwitchPlanner.Evaluate(current, versionRef, primaryRoot, IsVaccineEntryBusy());
            if (plan.Outcome != VersionSwitchOutcome.Proceed || primaryRoot is null)
            {
                AppFileLog.Log($"[Version] switch to '{versionRef}' refused: {plan.Outcome}");
                VersionDialogs.ShowNotice(plan.Message ?? VersionSwitchPlanner.CheckoutNotFoundMessage);
                return;
            }

            if (!VersionDialogs.Confirm(VersionMenuBuilder.ConfirmMessage(versionRef)))
            {
                AppFileLog.Log($"[Version] switch to '{versionRef}' cancelled at the confirm box");
                return;
            }

            // The modal dialog pumps messages: a hotkey may have started an
            // entry while it was open. Never exit mid-automation.
            if (IsVaccineEntryBusy())
            {
                AppFileLog.Log($"[Version] switch to '{versionRef}' refused: entry started during confirm");
                VersionDialogs.ShowNotice(VersionSwitchPlanner.EntryBusyMessage);
                return;
            }

            var command = VersionLauncher.BuildCommand(primaryRoot, versionRef, Environment.ProcessId);
            VersionLauncher.Start(command);
            AppFileLog.Log($"[Version] switching {current.Describe()} -> {versionRef}");
            ExitApplication();
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.SwitchVersion", ex);
            VersionDialogs.ShowNotice($"Could not switch versions: {ex.Message}\n\nVaccine Assist is still running.");
        }
        finally
        {
            _versionSwitchGuard.Exit();
        }
    }

    /// <summary>
    /// V-T-single-nav: the 2026-09-14 "SelectionChanged fires mid-
    /// InitializeComponent" bug-fix machinery (MainWindowTabSelectionPolicy/
    /// EnsureCloudTabLoaded) is gone entirely along with the TabControl it
    /// guarded — there's no SelectionChanged event left to fire early.
    /// Starts the Pioneer overlay controller once this window (and
    /// therefore the whole signed-in session) is actually up.
    /// </summary>
    private void MainWindow_OnLoaded(object sender, RoutedEventArgs e)
    {
        _pioneerOverlayController?.Start();
        _faxRunScheduler.Start();
    }

    private void MainWindow_OnClosed(object? sender, EventArgs e)
    {
        _dataEntryHotKey?.Dispose();
        _dataEntryHotKey = null;

        _macroCodesHotKey?.Dispose();
        _macroCodesHotKey = null;

        _ageMacroHotKey?.Dispose();
        _ageMacroHotKey = null;

        _helpHotKey?.Dispose();
        _helpHotKey = null;

        _trayIconController?.Dispose();
        _pioneerOverlayController?.Dispose();
        _faxRunScheduler.Dispose();

        _openFaxSettingsWindow?.Close();
        _openFaxSettingsWindow = null;

        _openFaxSendWindow?.Close();
        _openFaxSendWindow = null;

        _openBarcodeCheckWindow?.Close();
        _openBarcodeCheckWindow = null;

        _openHelpWindow?.Close();
        _openHelpWindow = null;

        // Covers both exit paths: MainWindow closing directly (chrome/
        // Alt+F4, or the tray's Exit — both only reach here now via
        // _allowRealClose) and Sign out (LogoutButton_OnClick/tray Sign
        // out -> App.xaml.cs's LoggedOut handler calls mainWindow.Close(),
        // which raises this same Closed event) — see _openMacroCodesPopup's
        // doc comment for why an orphaned popup is a real problem, not
        // just cosmetic.
        _openMacroCodesPopup?.Close();
        _openMacroCodesPopup = null;

        _openAgeMacroPopup?.Close();
        _openAgeMacroPopup = null;

        // V-T41 R5: cancel any in-flight Ctrl+Keypad 7 automation and close
        // its macro-codes picker if still open, same "an orphaned popup/run
        // must not survive sign-out or window-close" reasoning as the other
        // popups above.
        CancelVaccineEntryRun();

        _openVaccineEntryMacroPopup?.Close();
        _openVaccineEntryMacroPopup = null;

        _openFluPreferenceWindow?.Close();
        _openFluPreferenceWindow = null;
    }

    /// <summary>
    /// V-T41 R5 (Will, 2026-09-29 8:15pm brief, item 3, verbatim): "let's
    /// make the flow match the Ctrl+Keypad 2 flow we have right now, with
    /// an age window, then the macro codes, then the window disappears."
    /// Ctrl+Keypad 7 no longer opens DataEntryPopupWindow at all (BYPASSED,
    /// not deleted — the class/its tests are left in place in case a future
    /// round needs the guided-flow UI again, but nothing live constructs it
    /// any more); this method — still the one thing the hotkey, the tray
    /// menu's "Data entry" item, and the Pioneer overlay's "Data entry"
    /// item all call — now runs ShowVaccineEntryAgeMacroPrompt instead: age
    /// prompt, then the SAME age-filtered macro-codes picker the Ctrl+
    /// Keypad 2 flow uses, then this app's own PioneerEntryAutomation runs
    /// against whatever product was picked (see RunVaccineEntryAutomationAsync)
    /// instead of that flow's synthetic Ctrl+NumPad5 keypress.
    ///
    /// A repeat press while a run is already in flight (_vaccineEntryCts is
    /// non-null) is a no-op — the overlay's X is the way to stop it, not a
    /// second hotkey press starting a second, overlapping run. A repeat
    /// press while the macro-codes picker is already open re-activates that
    /// SAME instance (same "at most one instance" rule every other popup in
    /// this class follows) instead of stacking a second age prompt on top.
    /// </summary>
    private void ShowDataEntryPopup()
    {
        if (_vaccineEntryCts is not null || _vaccineEntryPreRunPending)
        {
            return;
        }

        // The Ctrl+Keypad 2 flow shares the picker, the clipboard and PioneerRx
        // focus: never start this flow on top of it.
        if (_ageMacroPromptShowing || _openAgeMacroPopup is not null)
        {
            AppFileLog.Log("[VaccineEntry] ignored: the Ctrl+Keypad 2 flow is in progress");
            return;
        }

        // Re-entrancy guard for the whole synchronous start (age prompt is a
        // nested modal loop, so a repeat hotkey press is delivered inside it).
        if (_dataEntryFlowStarting)
        {
            return;
        }

        if (_openVaccineEntryMacroPopup is not null)
        {
            _openVaccineEntryMacroPopup.BringToFront();
            return;
        }

        if (_vaccineEntryAgePromptShowing)
        {
            return;
        }

        _dataEntryFlowStarting = true;
        try
        {
            ShowVaccineEntryAgeMacroPrompt();
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.ShowDataEntryPopup", ex);
            VersionDialogs.ShowNotice("Couldn't start the vaccine entry. Please try again.");
        }
        finally
        {
            _dataEntryFlowStarting = false;
        }
    }

    /// <summary>
    /// V-T41 R5, item 3: age prompt -&gt; age-filtered macro-codes picker
    /// (identical URL-building to ShowAgeMacroPrompt's own
    /// AgeMacroCodesUrlBuilder.BuildUrl call) -&gt; once a dose is picked and
    /// the picker closes, RunVaccineEntryAutomationAsync runs this app's
    /// PioneerEntryAutomation against it. sendCtrlNumPad5OnClose is
    /// deliberately false here (unlike ShowAgeMacroPrompt) — that synthetic
    /// keypress exists only to trigger the EXTERNAL on-computer macro the
    /// Ctrl+Keypad 2 flow hands off to (see MacroCodesWindow's own doc
    /// comment); this flow runs its own automation instead and must never
    /// also fire that macro.
    ///
    /// Automation is kicked off from the popup's OWN Closed handler (not
    /// from onCodeCopied directly) so it only starts once MacroCodesWindow_OnClosed's
    /// SetForegroundWindow(previousForegroundWindow) has already run —
    /// same ordering ShowAgeMacroPrompt's synthetic-keypress path relies on
    /// (see MacroCodesWindow_OnClosed's own doc comment on why that delay
    /// matters).
    /// </summary>
    private void ShowVaccineEntryAgeMacroPrompt()
    {
        AppFileLog.Log("[VaccineEntry] age prompt");

        var previousForegroundWindow = GetForegroundWindow();
        AgePromptResult result;
        _vaccineEntryAgePromptShowing = true;
        try
        {
            result = AgePromptWindow.ShowAndGetResult();
        }
        finally
        {
            _vaccineEntryAgePromptShowing = false;
        }

        if (!result.Confirmed)
        {
            AppFileLog.Log("[VaccineEntry] age prompt cancelled");
            return;
        }

        var ageYears = result.Years;
        AppFileLog.Log($"[VaccineEntry] age {ageYears}");
        FlowTiming.Start("Ctrl+Keypad 7 picker");
        PrefetchPreferredFlu(ageYears);

        string? pickedCode = null;
        string? pickedLabel = null;
        string? pickedProduct = null;

        var url = AgeMacroCodesUrlBuilder.BuildUrl(_settings.CloudApiBaseUrl, ageYears);
        var popup = new MacroCodesWindow(
            _settings.CloudApiBaseUrl,
            _clipboardService,
            previousForegroundWindow,
            overrideUrl: url,
            sendCtrlNumPad5OnClose: false,
            onCodeCopied: (code, label, product) =>
            {
                pickedCode = code;
                pickedLabel = label;
                pickedProduct = product;
            },
            pageScript: BuildHotkeyScript(ageYears));

        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_openVaccineEntryMacroPopup, popup))
            {
                _openVaccineEntryMacroPopup = null;
            }

            if (pickedCode is not null)
            {
                FlowTiming.Start("Ctrl+Keypad 7 flu check");
                AppFileLog.Log($"[FluPrompt] Ctrl+Keypad 7 pick, build {BuildInfo.Current.Describe()}, age {ageYears}");
                _ = ContinueVaccineEntryAfterPickAsync(pickedCode, pickedLabel ?? "", pickedProduct ?? "", ageYears, previousForegroundWindow);
            }
            else
            {
                AppFileLog.Log("[VaccineEntry] macro picker closed with nothing picked");
            }
        };
        _openVaccineEntryMacroPopup = popup;

        AppFileLog.Log("[VaccineEntry] macro picker opened");
        popup.Show();
        popup.ActivateAndFocusWebView();
        FlowTiming.Mark("picker window shown");
    }

    /// <summary>The macro text + names the automation will run with (what was picked, or the preferred flu vaccine swapped in).</summary>
    private sealed record VaccineEntryPick(string MacroCode, string Label, string Product);

    /// <summary>
    /// Testing version "flu-preferred": between the picker closing and the
    /// automation starting. For a flu product that is NOT the preferred one
    /// for the patient's age (FluPreferenceRules), shows FluPreferenceWindow
    /// first; Cancel / X / Esc ends the entry here (automation never runs).
    /// Everything else (any non-flu product, age under 3, already-preferred
    /// flu) goes straight to RunVaccineEntryAutomationAsync exactly as before.
    /// </summary>
    private async Task ContinueVaccineEntryAfterPickAsync(string macroCode, string label, string product, int ageYears, IntPtr previousForegroundWindow)
    {
        _vaccineEntryPreRunPending = true;
        Task? run = null;
        try
        {
            var pick = await ApplyFluPreferenceAsync(macroCode, label, product, ageYears, previousForegroundWindow);
            if (pick is null)
            {
                AppFileLog.Log("[VaccineEntry] cancelled at the flu preference prompt");
                return;
            }

            // RunVaccineEntryAutomationAsync claims _vaccineEntryCts
            // synchronously before its first await, so the pending flag
            // below can drop right after this call without a gap.
            run = RunVaccineEntryAutomationAsync(pick.MacroCode, pick.Label, pick.Product, ageYears);
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.ContinueVaccineEntryAfterPickAsync", ex);
        }
        finally
        {
            _vaccineEntryPreRunPending = false;
        }

        if (run is not null)
        {
            await run;
        }
    }

    /// <summary>
    /// Testing version "flu-preferred": the page script that gives the macro
    /// picker Will's hotkeys (F preferred flu for the age, X Flucelvax, D Fluad,
    /// V mFLUSIVA, C preferred COVID) on any cloud version. Null (plain page)
    /// if building it fails - never blocks the popup.
    /// </summary>
    private string? BuildHotkeyScript(int? ageYears)
    {
        try
        {
            return Flu2HotkeyScript.Build(Flu2HotkeyPlan.For(ageYears, _settings.PreferredCovidAdult));
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.BuildHotkeyScript", ex);
            return null;
        }
    }

    /// <summary>Small non-activating "Checking ... stock..." box (not a modal message box: it closes itself when the lookup lands). Null if it could not be shown.</summary>
    private static Window? ShowCheckingNotice(string text)
    {
        try
        {
            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = new System.Windows.Controls.Border
                {
                    Padding = new Thickness(24, 14, 24, 14),
                    BorderThickness = new Thickness(1),
                    BorderBrush = System.Windows.Media.Brushes.Gray,
                    Background = System.Windows.Media.Brushes.White,
                    Child = new System.Windows.Controls.TextBlock { Text = text, FontSize = 15 },
                },
            };
            window.Show();
            return window;
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.ShowCheckingNotice", ex);
            return null;
        }
    }

    private string? _preferredFluPrefetchProduct;
    private DateTime _preferredFluPrefetchStartedUtc;
    private Task<PreferredFluResult>? _preferredFluPrefetch;

    private static readonly TimeSpan PreferredFluPrefetchFreshFor = TimeSpan.FromMinutes(3);

    /// <summary>Starts looking up the preferred flu product (and its current lot) for this age now, so it is ready when the flu popup needs it. Never throws.</summary>
    private void PrefetchPreferredFlu(int ageYears)
    {
        try
        {
            var product = FluPreferenceRules.PreferredFor(ageYears);
            if (product is null) return;
            StartPreferredFluLookup(new FluPreferencePrompt(
                ageYears, "", "", product.DisplayName, product.PreferredShortCodes, product.PreferredBandText, null));
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.PrefetchPreferredFlu", ex);
        }
    }

    private Task<PreferredFluResult> StartPreferredFluLookup(FluPreferencePrompt prompt)
    {
        var task = FluPreferenceResolver.ResolvePreferredWithTimeoutAsync(
            _vaccineApiService, prompt, DateOnly.FromDateTime(DateTime.Today), FluPreferenceResolver.LookupTimeout,
            ex => AppFileLog.LogException("MainWindow.PreferredFluLookup", ex));
        _preferredFluPrefetchProduct = prompt.PreferredName;
        _preferredFluPrefetchStartedUtc = DateTime.UtcNow;
        _preferredFluPrefetch = task;
        return task;
    }

    /// <summary>The prefetched lookup when it is for this product, recent, and not a failure; otherwise a new one.</summary>
    private Task<PreferredFluResult> GetPreferredFluLookup(FluPreferencePrompt prompt)
    {
        var cached = _preferredFluPrefetch;
        if (cached is not null
            && string.Equals(_preferredFluPrefetchProduct, prompt.PreferredName, StringComparison.Ordinal)
            && DateTime.UtcNow - _preferredFluPrefetchStartedUtc < PreferredFluPrefetchFreshFor
            && (!cached.IsCompleted || (cached.IsCompletedSuccessfully && cached.Result.IsAvailable)))
        {
            return cached;
        }

        return StartPreferredFluLookup(prompt);
    }

    /// <summary>Null = the pharmacist cancelled. Never throws for a lookup failure: the preferred option is then simply offered as unavailable.</summary>
    private async Task<VaccineEntryPick?> ApplyFluPreferenceAsync(string macroCode, string label, string product, int ageYears, IntPtr previousForegroundWindow)
    {
        var original = new VaccineEntryPick(macroCode, label, product);

        var parsed = MacroCodeParser.TryParse(macroCode);
        if (parsed is null)
        {
            AppFileLog.Log($"[FluPrompt] no prompt: could not read a short code from the picked macro text (age {ageYears})");
            return original; // RunVaccineEntryAutomationAsync logs the parse failure as before
        }

        AppFileLog.Log($"[FluPrompt] evaluating: {FluPreferenceRules.DescribeDecision(ageYears, parsed.Value.ShortCode)}");
        var prompt = FluPreferenceRules.Evaluate(ageYears, parsed.Value.ShortCode);
        if (prompt is null)
        {
            return original;
        }

        AppFileLog.Log(prompt.RangeWarningOnly
            ? $"[VaccineEntry] flu age-range warning: selected {prompt.SelectedName}, age {ageYears}"
            : $"[VaccineEntry] flu preference prompt: selected {prompt.SelectedName}, preferred {prompt.PreferredName}, age {ageYears}");

        // INSTANT popup (Will, 2026-10-22: "not fast enough ... should really
        // be instant"): the window used to appear only AFTER two sequential
        // cloud calls (vaccines, then lots; up to 10 s). It now shows at once
        // and the preferred button enables when the lookup lands. The lookup
        // was started when the age was entered (PrefetchPreferredFlu), so it
        // is normally already done.
        FlowTiming.Mark("flu popup opening");
        // FluMist (Will, 2026-10-22: "People who want flumist want flumist"): only an
        // age-range warning, no preferred product, so nothing to look up.
        var preferredLookup = prompt.RangeWarningOnly
            ? Task.FromResult(PreferredFluResult.Unavailable(prompt.ApprovedNote ?? ""))
            : GetPreferredFluLookup(prompt);

        var window = new FluPreferenceWindow(prompt, preferredLookup);
        _openFluPreferenceWindow = window;
        FluPreferenceChoice choice;
        try
        {
            window.ShowDialog();
            choice = window.Choice;
        }
        finally
        {
            if (ReferenceEquals(_openFluPreferenceWindow, window))
            {
                _openFluPreferenceWindow = null;
            }
        }

        // The preferred button is clickable at once; the stock/lot lookup (started at age
        // entry) is awaited only now, if it is still running. Never enters without a usable lot.
        PreferredFluResult preferred = PreferredFluResult.Unavailable("");
        if (choice == FluPreferenceChoice.ProceedPreferred)
        {
            // Still running: say so instead of leaving the screen blank (closed as soon as it lands).
            Window? checking = preferredLookup.IsCompleted ? null : ShowCheckingNotice($"Checking {prompt.PreferredName} stock...");
            try
            {
                preferred = await preferredLookup;
            }
            catch (Exception ex)
            {
                AppFileLog.LogException("MainWindow.PreferredFluLookupAwait", ex);
                preferred = PreferredFluResult.Unavailable($"{prompt.PreferredName} could not be looked up right now.");
            }
            finally
            {
                try { checking?.Close(); } catch (Exception) { /* already gone */ }
            }

            if (!preferred.IsAvailable)
            {
                AppFileLog.Log($"[VaccineEntry] flu preference: {prompt.PreferredName} chosen but not enterable: {preferred.UnavailableReason}");
                VersionDialogs.ShowNotice($"{prompt.PreferredName} isn't in stock ({preferred.UnavailableReason}) so nothing was entered. Pick it again after fixing stock, or choose the other vaccine.");
                return null;
            }
        }

        // Focus back where the pharmacist was (PioneerRx), same as the
        // macro picker does when it closes.
        if (choice != FluPreferenceChoice.Cancel && previousForegroundWindow != IntPtr.Zero)
        {
            try { SetForegroundWindow(previousForegroundWindow); } catch { /* best-effort */ }
        }

        switch (choice)
        {
            case FluPreferenceChoice.ProceedPreferred when preferred.Choice is { } chosen:
                AppFileLog.Log($"[VaccineEntry] flu preference: proceeding with preferred {prompt.PreferredName} ({chosen.Vaccine.ShortCode}) instead of {prompt.SelectedName}");
                return new VaccineEntryPick(chosen.MacroCode, chosen.Vaccine.Name, prompt.PreferredName);
            case FluPreferenceChoice.ProceedSelected:
                AppFileLog.Log($"[VaccineEntry] flu preference: proceeding with selected {prompt.SelectedName}");
                return original;
            default:
                return null;
        }
    }

    /// <summary>
    /// V-T41 R5, items 2-4: runs PlaceholderVaccineEntrySequence against the
    /// vaccine `macroCode` (a MacroCodesWindow onCodeCopied payload) refers
    /// to.
    ///
    /// ITEM 2 (Will: "I also wonder if the vaccine assist data entry window
    /// visually blocking the priority window before has any impact?"): by
    /// construction, AgePromptWindow and the macro-codes picker are ALREADY
    /// closed by the time this runs (the picker's own Closed handler is
    /// what calls this) — the only OTHER activatable Vaccine Assist window
    /// that could still be visible is MainWindow itself, so that's the one
    /// explicit check below, hidden to the tray before the first key is
    /// sent and logged either way.
    ///
    /// ITEM 3: parses the macro text (MacroCodeParser), resolves the real
    /// Vaccine catalog row by short code (MacroCodeVaccineResolver) against
    /// GetVaccinesAsync(), resolves the protocol physician for that vaccine
    /// + age (same IVaccineApiService.ResolvePhysicianAsync
    /// DataEntryPopupViewModel.BuildLivePayloadAsync uses), and builds a
    /// VaccineEntryPayload the SAME shape that method builds — Quantity/
    /// Directions fall back through VaccineEntryDefaults exactly like the
    /// old guided flow did.
    ///
    /// ITEM 4: ShowEntryStatus/UpdateEntryStatusStep/HideEntryStatus drive
    /// the overlay panel; _vaccineEntryCts is what its X button cancels.
    /// </summary>
    private async Task RunVaccineEntryAutomationAsync(string macroCode, string label, string product, int ageYears)
    {
        AppFileLog.Log($"[VaccineEntry] picked \"{product}\" ({label})");

        using var cts = new CancellationTokenSource();
        _vaccineEntryCts = cts;
        _vaccineEntryCurrentStepName = null;
        _pioneerOverlayController?.ShowEntryStatus("Preparing…");

        var hiddenWindows = new List<string>();
        // Same "no tray icon to restore from" guard MainWindow_OnStateChanged/
        // MainWindow_OnClosing already use — hiding MainWindow with no tray
        // icon (rare: only when TrayIconController's own construction threw)
        // would strand the pharmacist with no way to bring it back.
        if (IsVisible && _trayIconController is not null)
        {
            HideToTray();
            hiddenWindows.Add("MainWindow");
        }
        AppFileLog.Log($"[VaccineEntry] windows hidden before automation: {(hiddenWindows.Count > 0 ? string.Join(", ", hiddenWindows) : "none (nothing else visible)")}");

        try
        {
            var parsed = MacroCodeParser.TryParse(macroCode);
            if (parsed is null)
            {
                AppFileLog.Log("[VaccineEntry] FAILED — couldn't parse the picked macro code.");
                return;
            }

            PioneerEntrySequenceResult? result = null;
            try
            {
                // REVIEWER FIX (non-blocking, V-T41 R5): widened to cover
                // GetVaccinesAsync/ResolvePhysicianAsync too, not just the
                // FlaUI sequence itself — a cancel that lands BEFORE
                // PioneerEntrySequenceRunner.RunAsync ever starts (e.g. the
                // overlay's X clicked during the initial vaccine-lookup
                // round trip) now also logs "Halted by user" instead of
                // falling through to the generic catch below and logging a
                // raw exception dump for what was really just a cancel.
                var vaccines = await _vaccineApiService.GetVaccinesAsync(cts.Token);
                var vaccine = MacroCodeVaccineResolver.FindByShortCode(vaccines, parsed.Value.ShortCode);
                if (vaccine is null)
                {
                    AppFileLog.Log($"[VaccineEntry] FAILED — no vaccine on file with short code \"{parsed.Value.ShortCode}\".");
                    return;
                }

                var physician = await _vaccineApiService.ResolvePhysicianAsync(vaccine.Id, ageYears, cts.Token);
                if (physician is null)
                {
                    AppFileLog.Log($"[VaccineEntry] FAILED — no protocol physician configured for {vaccine.Name} at age {ageYears}.");
                    return;
                }

                var quantity = VaccineEntryDefaults.ResolveQuantity(vaccine).Value;
                var directions = VaccineEntryDefaults.ResolveDirections(vaccine).Value;
                var hasLot = !string.IsNullOrWhiteSpace(parsed.Value.LotNumber) && !string.IsNullOrWhiteSpace(parsed.Value.ExpirationMacroFormat);

                var payload = new VaccineEntryPayload(
                    vaccine.ShortCode, parsed.Value.LotNumber, parsed.Value.ExpirationMacroFormat, AdminSiteDisplayText: "",
                    Ndc: vaccine.Ndc ?? "",
                    PhysicianAlternateId: physician.AlternateId,
                    SkipLotAndExpiration: !hasLot,
                    Quantity: quantity,
                    Directions: directions,
                    VaccineName: vaccine.Name);

                var dryRun = !PioneerRxPresence.IsPresent();
                var context = new PioneerEntryStepContext(payload, dryRun, message => LogVaccineEntryStep(message))
                {
                    RequestTextPrompt = (title, message, allowSkip) => TextEntryPromptWindow.ShowAndGetResult(title, message, allowSkip, this),
                    SaveQuantityAsync = q => SaveVaccineEntryFieldAsync(() => _vaccineApiService.UpdateVaccineQuantityAsync(vaccine.Id, q)),
                    SaveDirectionsAsync = d => SaveVaccineEntryFieldAsync(() => _vaccineApiService.UpdateVaccineDirectionsAsync(vaccine.Id, d)),
                };

                result = await PioneerEntrySequenceRunner.RunAsync(_pioneerEntrySequence, context, cts.Token);
            }
            catch (OperationCanceledException)
            {
                AppFileLog.Log($"[VaccineEntry] Halted by user at step {_vaccineEntryCurrentStepName ?? "(unknown)"}.");
                return;
            }

            if (cts.Token.IsCancellationRequested)
            {
                AppFileLog.Log($"[VaccineEntry] Halted by user at step {result?.FirstFailure?.StepName ?? _vaccineEntryCurrentStepName ?? "(unknown)"}.");
            }
            else if (result?.Success == true)
            {
                AppFileLog.Log("[VaccineEntry] completed.");
            }
            else
            {
                AppFileLog.Log($"[VaccineEntry] stopped at \"{result?.FirstFailure?.StepName}\" — {result?.FirstFailure?.Message}");
            }
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.RunVaccineEntryAutomationAsync", ex);
        }
        finally
        {
            _pioneerOverlayController?.HideEntryStatus();
            _vaccineEntryCts = null;
        }
    }

    /// <summary>Parses the leading "[StepName] " prefix every
    /// PioneerEntrySequenceRunner log line carries (see RunOneStepAsync)
    /// so the overlay's step line and a "Halted by user at step ..."
    /// message both name the right step, without RunVaccineEntryAutomationAsync
    /// needing its own separate step-tracking hook into the runner.</summary>
    private void LogVaccineEntryStep(string message)
    {
        AppFileLog.Log($"[VaccineEntry] {message}");

        if (message.Length > 1 && message[0] == '[')
        {
            var close = message.IndexOf(']');
            if (close > 1)
            {
                var stepName = message[1..close];
                _vaccineEntryCurrentStepName = stepName;
                _pioneerOverlayController?.UpdateEntryStatusStep(stepName);
            }
        }
    }

    /// <summary>Same "a failed save must not abort the entry" posture as
    /// DataEntryPopupViewModel.SaveVaccineFieldAsync — see that method's
    /// own doc comment.</summary>
    private static async Task<bool> SaveVaccineEntryFieldAsync(Func<Task<Vaccine>> save)
    {
        try
        {
            await save();
            return true;
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.SaveVaccineEntryFieldAsync", ex);
            return false;
        }
    }

    /// <summary>V-T41 R5, item 4: the entry-status overlay's X button —
    /// PioneerOverlayController.EntryStatusCancelRequested. Best-effort;
    /// cancelling an already-disposed/null token source is harmless.</summary>
    private void CancelVaccineEntryRun()
    {
        try
        {
            _vaccineEntryCts?.Cancel();
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.CancelVaccineEntryRun", ex);
        }
    }

    /// <summary>
    /// Ctrl+Keypad 8 (Will, 2026-09-13). Same "at most one instance, re-activate
    /// instead of stacking" rule as ShowDataEntryPopup above — see
    /// _openMacroCodesPopup's doc comment. Captures the current foreground
    /// window (typically PioneerRx, if that's what the pharmacist was
    /// working in) via GetForegroundWindow() BEFORE showing the popup, so
    /// MacroCodesWindow can restore it on close — see that window's
    /// constructor/Closed handler. Works fine while MainWindow itself is
    /// hidden to the tray, same as ShowDataEntryPopup.
    /// </summary>
    private void ShowMacroCodesPopup()
    {
        if (_openMacroCodesPopup is not null)
        {
            _openMacroCodesPopup.BringToFront();
            return;
        }

        FlowTiming.Start("Ctrl+Keypad 8");
        var previousForegroundWindow = GetForegroundWindow();
        var popup = new MacroCodesWindow(
            _settings.CloudApiBaseUrl,
            _clipboardService,
            previousForegroundWindow,
            onCodeCopied: (code, _, _) =>
            {
                // Ctrl+Keypad 8 has no patient age, so the preferred-flu prompt cannot run here.
                // Logged so a log shows which path a pick took (short code only, no lot).
                AppFileLog.Log($"[FluPrompt] Ctrl+Keypad 8 pick '{MacroCodeParser.TryParse(code)?.ShortCode}': no prompt - this popup has no patient age (use Ctrl+Keypad 2 or 7)");
            },
            pageScript: BuildHotkeyScript(null));

        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_openMacroCodesPopup, popup))
            {
                _openMacroCodesPopup = null;
            }
        };
        _openMacroCodesPopup = popup;

        popup.Show();
        // FOCUS FIX (Will, 2026-09-28): Show() alone doesn't grab keyboard
        // focus away from whatever hotkey-triggered popups launch on top
        // of (typically PioneerRx) — see
        // MacroCodesWindow.ActivateAndFocusWebView's doc comment.
        popup.ActivateAndFocusWebView();
        FlowTiming.Mark("picker window shown");
    }

    /// <summary>
    /// Originally Ctrl+Keypad 4 (Will, 2026-09-25, verbatim): "Add new
    /// hotkey Ctrl+Keypad 4 that shows a screen to enter patient age, then
    /// shows the macro codes page filtered to only show vaccines suitable
    /// for their age range, then when someone clicks the macro code, it
    /// copies the code, closes that screen, and pushes Ctrl+Keypad 2,
    /// which will activate our on-computer macro. The macro will take
    /// care of the rest." Same "at most one instance, re-activate instead
    /// of stacking" rule as ShowMacroCodesPopup above — see
    /// _openAgeMacroPopup's doc comment.
    ///
    /// Round 2, same day (Will, verbatim): "Fro the new ctrl+keypad 4
    /// item, make it ctrl+keypad 2 to start it and then it runs the macro
    /// at the end with ctrl + keypad 5." So the hotkey that reaches this
    /// method is now Ctrl+Keypad 2 (see MainWindow's _ageMacroHotKey), and
    /// the synthetic keypress MacroCodesWindow sends once a code is
    /// copied is now Ctrl+Keypad 5 (see sendCtrlNumPad5OnClose below) —
    /// not the Ctrl+Keypad 2 the original brief described, which would
    /// now collide with this very hotkey.
    ///
    /// Captures the foreground window BEFORE showing the age prompt (not
    /// after, and not right before opening the macro-codes window) so
    /// whatever the pharmacist was doing (typically PioneerRx) — not this
    /// app's own AgePromptWindow — is what gets restored once a code is
    /// copied; see MacroCodesWindow's previousForegroundWindow parameter
    /// and MacroCodesWindow_OnClosed.
    ///
    /// AgePromptWindow.ShowAndGetResult is modal (ShowDialog) — reached
    /// directly from the hotkey's Pressed event (itself raised
    /// synchronously from GlobalHotKey.WndProc), same posture as the
    /// other two hotkey handlers above, which also do their popup
    /// creation/showing synchronously on this callback.
    /// </summary>
    private void ShowAgeMacroPrompt()
    {
        if (_openAgeMacroPopup is not null)
        {
            _openAgeMacroPopup.BringToFront();
            return;
        }

        if (_ageMacroPromptShowing)
        {
            return;
        }

        // Shares the picker, the clipboard and PioneerRx focus with the
        // Ctrl+Keypad 7 flow: never start on top of it.
        if (IsVaccineEntryBusy() || _vaccineEntryAgePromptShowing || _dataEntryFlowStarting || _openVaccineEntryMacroPopup is not null)
        {
            AppFileLog.Log("[AgeMacro] ignored: the Ctrl+Keypad 7 entry is in progress");
            return;
        }

        AppFileLog.Log("[AgeMacro] prompt");

        var previousForegroundWindow = GetForegroundWindow();
        AgePromptResult result;
        _ageMacroPromptShowing = true;
        try
        {
            result = AgePromptWindow.ShowAndGetResult();
        }
        finally
        {
            _ageMacroPromptShowing = false;
        }

        if (!result.Confirmed)
        {
            AppFileLog.Log("[AgeMacro] cancelled");
            return;
        }

        AppFileLog.Log($"[AgeMacro] age {result.Years}");
        FlowTiming.Start("Ctrl+Keypad 2 picker");
        PrefetchPreferredFlu(result.Years);

        // What the clipboard held before the picker puts a vaccine code on it (restored if the flu prompt is cancelled).
        var clipboardBefore = ClipboardSnapshot.Capture();
        var url = AgeMacroCodesUrlBuilder.BuildUrl(_settings.CloudApiBaseUrl, result.Years);
        var popup = new MacroCodesWindow(
            _settings.CloudApiBaseUrl,
            _clipboardService,
            previousForegroundWindow,
            overrideUrl: url,
            sendCtrlNumPad5OnClose: true,
            // Testing version "flu-preferred": this flow's entry is done by the
            // external macro (Ctrl+NumPad5), so the preferred-flu prompt has to
            // run here, after the picker closed and before that keypress.
            beforeSendCtrlNumPad5Async: async (code, label, product) =>
            {
                FlowTiming.Start("Ctrl+Keypad 2 flu check");
                AppFileLog.Log($"[FluPrompt] Ctrl+Keypad 2 pick, build {BuildInfo.Current.Describe()}, age {result.Years}");
                // Hold the "age prompt showing" guard so a repeat Ctrl+Keypad 2
                // press while the dialog is up can't stack a second flow.
                _ageMacroPromptShowing = true;
                try
                {
                    VaccineEntryPick? pick;
                    try
                    {
                        pick = await ApplyFluPreferenceAsync(code, label, product, result.Years, previousForegroundWindow);
                    }
                    catch (Exception ex)
                    {
                        // Never run the macro with a code the flu check did not clear:
                        // log, put the clipboard back, tell the pharmacist, stop.
                        AppFileLog.LogException("MainWindow.AgeMacroFluPrompt", ex);
                        AppFileLog.Log("[FluPrompt] flu check failed; macro NOT run");
                        await clipboardBefore.RestoreAsync();
                        VersionDialogs.ShowNotice("Couldn't check the preferred flu vaccine, so nothing was entered. Please try again.");
                        return false;
                    }

                    if (pick is null)
                    {
                        // Cancelled: the page already put the non-preferred code on the clipboard.
                        await clipboardBefore.RestoreAsync();
                        return false;
                    }

                    if (!string.Equals(pick.MacroCode, code, StringComparison.Ordinal))
                    {
                        var swapped = await ClipboardRetry.TrySetAsync(
                            NativeClipboard.SetText,
                            pick.MacroCode,
                            onFailure: (attempt, ex) => AppFileLog.Log($"[FluPrompt] clipboard swap attempt {attempt} failed: {ex.GetType().Name}"));
                        if (!swapped)
                        {
                            AppFileLog.Log($"[FluPrompt] could not switch the clipboard to {pick.Product}; macro NOT run");
                            await clipboardBefore.RestoreAsync();
                            VersionDialogs.ShowNotice($"Couldn't switch to {pick.Product} \u2014 the clipboard is busy. Nothing was entered; try again.");
                            return false;
                        }

                        AppFileLog.Log($"[FluPrompt] clipboard switched to the preferred flu vaccine {pick.Product}");
                    }

                    return true;
                }
                finally
                {
                    _ageMacroPromptShowing = false;
                }
            },
            pageScript: BuildHotkeyScript(result.Years));

        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_openAgeMacroPopup, popup))
            {
                _openAgeMacroPopup = null;
            }
        };
        _openAgeMacroPopup = popup;

        AppFileLog.Log("[AgeMacro] opened");
        popup.Show();
        // FOCUS FIX (Will, 2026-09-28, 1:14pm): "the macro-codes popup
        // appears but does NOT have keyboard focus... he needs the popup
        // focused so pressing F immediately picks Flucelvax." The age
        // prompt that just closed (AgePromptWindow.ShowAndGetResult,
        // modal) leaves PioneerRx (captured above as
        // previousForegroundWindow) as the foreground window, so this
        // popup needs the same foreground-stealing sequence
        // DataEntryPopupWindow uses — see
        // MacroCodesWindow.ActivateAndFocusWebView's doc comment.
        popup.ActivateAndFocusWebView();
        FlowTiming.Mark("picker window shown");
    }

    /// <summary>V-T53: tray menu's "Vaccine faxes — Settings" — same
    /// at-most-one-instance/re-activate rule as the data-entry/macro-codes
    /// popups.</summary>
    private void ShowFaxSettings()
    {
        if (_openFaxSettingsWindow is not null)
        {
            _openFaxSettingsWindow.Activate();
            return;
        }

        var viewModel = new FaxSettingsViewModel(_settings, _localSettingsService, _faxCredentialStore, _faxHttpClient);
        // Notifyre-key-visibility follow-up (Will, 2026-09-28): rebuild
        // the orchestrator's live IFaxClient from whatever's now on disk
        // every time Settings persists a credential/provider change — see
        // RebuildFaxClient's own doc comment for the "not done for phase
        // 1" gap this closes.
        viewModel.CredentialsSaved += RebuildFaxClient;
        var window = new FaxSettingsWindow(viewModel);
        window.Closed += (_, _) =>
        {
            viewModel.CredentialsSaved -= RebuildFaxClient;
            if (ReferenceEquals(_openFaxSettingsWindow, window))
            {
                _openFaxSettingsWindow = null;
            }
        };
        _openFaxSettingsWindow = window;
        window.Show();
    }

    /// <summary>Notifyre-key-visibility follow-up (Will, 2026-09-28):
    /// "the real send path ... must read the STORED token, never a
    /// transient textbox value" — App.xaml.cs originally built
    /// _faxRunOrchestrator's IFaxClient ONCE at startup from whatever
    /// credentials were on disk then (see its own "not done for phase 1"
    /// comment), so a token saved mid-session never took effect until a
    /// restart. Re-reads FaxCredentialStore + the current provider right
    /// after Fax settings saves anything, and swaps the orchestrator's
    /// client for a fresh one built from that — same
    /// FaxClientFactory.Create call App.xaml.cs's startup path uses.</summary>
    private void RebuildFaxClient()
    {
        var freshCredentials = _faxCredentialStore.Load() ?? new FaxCredentials();
        var freshClient = FaxClientFactory.Create(_settings.Fax.Provider, _faxHttpClient, freshCredentials);
        _faxRunOrchestrator.UpdateFaxClient(freshClient);
    }

    /// <summary>V-T53: tray menu's "Open fax folder" — the shared
    /// %AppData%\VaccineAssist\fax\ root (outbox/sent/failed/runs/
    /// ledger.json/prescribers.json all live under it).</summary>
    private void OpenFaxFolder()
    {
        try
        {
            var faxDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VaccineAssist", "fax");
            System.IO.Directory.CreateDirectory(faxDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{faxDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.OpenFaxFolder", ex);
        }
    }

    /// <summary>
    /// V-T65 R4 (Will, verbatim, 2026-09-29): "make the menu be called
    /// 'Vaccines-Send PCP faxes', have that open a dialogue window where
    /// you can selec tht efile then push send then see the results
    /// below." Tray icon -> ONE window (FaxSendWindow) that owns BOTH the
    /// file picker AND the results grid — nothing sends until Will
    /// presses Send inside it (replaces the old immediate-send-on-pick
    /// flow and the separate FaxRunSummaryWindow). Same
    /// re-activate-not-stack rule as ShowFaxSettings.
    /// </summary>
    private void ShowFaxSendWindow()
    {
        if (_openFaxSendWindow is not null)
        {
            _openFaxSendWindow.Activate();
            return;
        }

        // V-T65 R5: wraps the SAME FaxSendCoordinator every time — closing
        // this window never cancels a send or stops polling, and
        // reopening it (this path) re-binds to whatever state the
        // coordinator already has (see FaxSendViewModel's doc comment).
        var viewModel = new FaxSendViewModel(_faxSendCoordinator);
        var window = new FaxSendWindow(viewModel);
        window.Closed += (_, _) =>
        {
            // Reviewer fix (V-T65 R5 REQUEST_CHANGES, 2026-09-29):
            // without this, every open/close cycle left this VM's
            // PropertyChanged subscription rooted in the session-long
            // _faxSendCoordinator forever — see FaxSendViewModel's own
            // doc comment on the leak this closes.
            viewModel.Dispose();
            if (ReferenceEquals(_openFaxSendWindow, window))
            {
                _openFaxSendWindow = null;
            }
        };
        _openFaxSendWindow = window;
        window.Show();
    }

    /// <summary>
    /// Barcode check (Will, 2026-11-18, HQ MSG#1555): menu row -> one small
    /// window where a list of numbers is loaded and scans are checked
    /// against it. Self-contained; a failure here is logged and swallowed
    /// so it can never take the app down. Closing the window wipes the list
    /// (BarcodeCheckWindow's Closed handler), so every open starts blank.
    /// </summary>
    private void ShowBarcodeCheckWindow()
    {
        try
        {
            if (_openBarcodeCheckWindow is not null)
            {
                _openBarcodeCheckWindow.Activate();
                return;
            }

            var sounds = new BarcodeSoundPlayer();
            var window = new BarcodeCheckWindow(new BarcodeCheckViewModel(sounds));
            window.Closed += (_, _) =>
            {
                sounds.Dispose();
                if (ReferenceEquals(_openBarcodeCheckWindow, window))
                {
                    _openBarcodeCheckWindow = null;
                }
            };
            _openBarcodeCheckWindow = window;
            window.Show();
            window.Activate();
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.ShowBarcodeCheckWindow", ex);
            _openBarcodeCheckWindow = null;
        }
    }

    /// <summary>Ctrl+/ pressed: close the Help window if it is open, else open it.</summary>
    private void ToggleHelpWindow() => ShowHelpWindow(toggle: true);

    /// <summary>
    /// Help window (Will, 2026-12-22, MSG#2126). Only one at a time: with
    /// <paramref name="toggle"/> (the hotkey) an open window is closed; without
    /// it (the tray row) an open window is brought to the front. A failure is
    /// logged and swallowed so it can never take the app down.
    /// </summary>
    private void ShowHelpWindow(bool toggle)
    {
        try
        {
            if (_openHelpWindow is not null)
            {
                if (toggle)
                {
                    _openHelpWindow.Close();
                }
                else
                {
                    _openHelpWindow.Activate();
                }
                return;
            }

            var window = new HelpWindow();
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_openHelpWindow, window))
                {
                    _openHelpWindow = null;
                }
            };
            _openHelpWindow = window;
            window.Show();
            window.Activate();
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("MainWindow.ShowHelpWindow", ex);
            _openHelpWindow = null;
        }
    }

    /// <summary>V-T65 R6 (Will, verbatim, 2026-09-29): the "duplicates
    /// found" alert FaxSendCoordinator.ConfirmDuplicates invokes right
    /// before a send actually starts. Owned by this window (whichever is
    /// currently frontmost — the tray-launched FaxSendWindow is always a
    /// child action from here) so it's centered sensibly instead of
    /// popping up unowned.</summary>
    private FaxDuplicateChoice? ShowFaxDuplicateConfirmDialog(IReadOnlyList<FaxDuplicateMatch> duplicates)
    {
        var dialog = new FaxDuplicateConfirmWindow(duplicates) { Owner = this };
        dialog.ShowDialog();
        return dialog.Choice;
    }

    /// <summary>
    /// Shared by the tray menu's Sign out item — sets _allowRealClose
    /// FIRST so App.xaml.cs's LoggedOut handler (which calls
    /// mainWindow.Close()) isn't intercepted by MainWindow_OnClosing and
    /// redirected back to the tray.
    ///
    /// SECURITY REVIEW FIX (stale embedded session, blocker): clears the
    /// embedded WebView2's own browsing data (cookies/localStorage — see
    /// CloudPageView.ClearBrowsingDataAsync's doc comment) BEFORE raising
    /// LoggedOut, i.e. before App.xaml.cs can show a fresh LoginWindow for
    /// the next pharmacist. Previously only the native/desktop session
    /// (_authService.SignOutAsync/SessionStore.Delete) was cleared —
    /// the cloud page's OWN supabase-js session in that shared profile
    /// would silently survive, so the NEXT sign-in's embedded page could
    /// still show the PREVIOUS pharmacist's account.
    /// </summary>
    /// <summary>Signs out exactly like the tray menu's Sign out item. Also
    /// used by App.xaml.cs when the running session ends for good
    /// (SessionKeeper.SessionEnded) so the user lands on the sign-in
    /// window instead of a shell that silently has no session.</summary>
    public System.Threading.Tasks.Task ForceSignOutAsync() => SignOutAndRaiseLoggedOutAsync();

    private async System.Threading.Tasks.Task SignOutAndRaiseLoggedOutAsync()
    {
        _allowRealClose = true;
        await _cloudPageView.ClearBrowsingDataAsync(TimeSpan.FromSeconds(5));
        await _authService.SignOutAsync();
        LoggedOut?.Invoke(this, EventArgs.Empty);
    }
}

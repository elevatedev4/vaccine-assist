using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using VaccineAssist.Desktop.Common;
using VaccineAssist.Desktop.Fax;
using VaccineAssist.Desktop.Logging;
using VaccineAssist.Desktop.Settings;
using VaccineAssist.Desktop.ViewModels;

namespace VaccineAssist.Desktop.Services;

/// <summary>
/// Owns the fax-send queue + status refresh for the WHOLE app session —
/// V-T65 R5 (Will, verbatim, 2026-09-29): "allow the app to work from the
/// background to send faxes since it may take some time" / a fax showing
/// stuck "InProcess" after it had actually gone through. Constructed ONCE
/// in App.xaml.cs alongside FaxRunOrchestrator/FaxRunScheduler and handed
/// to MainWindow, which passes the SAME instance into every
/// FaxSendViewModel it builds (see MainWindow.xaml.cs's ShowFaxSendWindow)
/// — closing Views/FaxSendWindow.xaml does not cancel a send or stop
/// polling, and reopening it re-binds to whatever this coordinator is
/// already doing.
///
/// FaxSendViewModel used to own all of this directly (V-T65 R4); it's now
/// a thin pass-through over an instance of this class so the window/tests
/// keep the exact same public surface while the actual state lives here.
///
/// SendAsync itself still calls FaxRunOrchestrator.RunAsync exactly like
/// before (no new send pipeline) — what's new is _refreshTimer, which
/// re-reads the (already-existing) fax ledger every few seconds while
/// anything is Queued/InProcess and updates Rows in place, so the window
/// reflects FaxRunScheduler's background FaxReceiptPoller ticks instead of
/// showing a one-time snapshot frozen at the moment Send returned.
/// </summary>
public sealed class FaxSendCoordinator : ObservableObject
{
    /// <summary>How often to re-read the local ledger.json and refresh
    /// Rows while anything is non-terminal — a cheap file read, NOT a
    /// Notifyre call (FaxRunScheduler/FaxReceiptPoller own the actual
    /// network polling cadence — see FaxPollSchedule). Short enough that
    /// the UI catches up quickly after FaxRunScheduler's own 15s tick
    /// updates the ledger.</summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    private readonly FaxRunOrchestrator _orchestrator;
    private readonly AppSettings _settings;
    private readonly IFaxLedger _ledger;
    private readonly IFaxRunHistoryStore _historyStore;
    private readonly DispatcherTimer _refreshTimer;

    private FaxSendState _state = FaxSendState.NoFile;
    private string? _filePath;
    private string? _statusMessage;
    private string? _rejectionMessage;
    private FaxRunSummary? _summary;
    private int _lastInProcessCount;

    public FaxSendCoordinator(
        FaxRunOrchestrator orchestrator,
        AppSettings settings,
        IFaxLedger ledger,
        IFaxRunHistoryStore historyStore)
    {
        _orchestrator = orchestrator;
        _settings = settings;
        _ledger = ledger;
        _historyStore = historyStore;

        Rows = new ObservableCollection<FaxRunRowSummary>();
        History = new ObservableCollection<FaxRunSummary>();
        SendCommand = new AsyncRelayCommand(SendAsync, () => State == FaxSendState.FileChosen);
        RetryCommand = new AsyncRelayCommand<FaxRunRowSummary>(RetryAsync, row =>
            row is not null && string.Equals(row.Status, nameof(FaxLedgerStatus.Failed), StringComparison.OrdinalIgnoreCase));

        _refreshTimer = new DispatcherTimer { Interval = RefreshInterval };
        _refreshTimer.Tick += (_, _) => RefreshRowsFromLedger();

        LoadHistory();
    }

    /// <summary>Raised whenever InProcessCount changes — TrayIconController
    /// subscribes to update the tray tooltip ("Faxes: N in process") while
    /// anything is in flight, regardless of whether FaxSendWindow is
    /// currently open.</summary>
    public event EventHandler? InProcessCountChanged;

    public FaxSendState State
    {
        get => _state;
        private set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(CanChooseFile));
                OnPropertyChanged(nameof(IsSending));
                (SendCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public string? FilePath
    {
        get => _filePath;
        private set => SetProperty(ref _filePath, value);
    }

    public string? FileName => string.IsNullOrEmpty(FilePath) ? null : Path.GetFileName(FilePath);

    public bool CanChooseFile => State != FaxSendState.Sending;

    public bool IsSending => State == FaxSendState.Sending;

    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string? RejectionMessage
    {
        get => _rejectionMessage;
        private set
        {
            if (SetProperty(ref _rejectionMessage, value))
            {
                OnPropertyChanged(nameof(HasRejection));
            }
        }
    }

    public bool HasRejection => !string.IsNullOrEmpty(RejectionMessage);

    /// <summary>V-T65 R6 (Will, verbatim, 2026-09-29): set by MainWindow
    /// right after constructing this coordinator — shows the "duplicates
    /// found" dialog (a real WPF Window, so it can't live here; see
    /// Views/FaxDuplicateConfirmWindow) and returns Will's choice, or null
    /// if he closed/cancelled it without choosing. Left null in tests that
    /// don't exercise the duplicate path — SendAsync only calls this when
    /// Preview actually found duplicates, and every test uses a fresh temp
    /// FaxFileLedger with nothing in it yet, so there's never anything to
    /// confirm.</summary>
    public Func<IReadOnlyList<FaxDuplicateMatch>, FaxDuplicateChoice?>? ConfirmDuplicates { get; set; }

    /// <summary>Will, HQ MSG#2116: "Don't show the details in the dialogue
    /// that asks if you want to resend, just a count summary with a link
    /// to view more details." Set by MainWindow; when set it replaces
    /// ConfirmDuplicates and is shown whenever the file has already-sent
    /// rows OR previously failed faxes (see FaxResendSummary). Same
    /// return contract: null = cancelled.</summary>
    public Func<FaxResendSummary, FaxDuplicateChoice?>? ConfirmResend { get; set; }

    /// <summary>Set by MainWindow (a real MessageBox): asked before
    /// retrying a fax Notifyre never confirmed ("Notifyre never confirmed
    /// this fax. Send it again?"). Left null = never retry such a row —
    /// safe default, same posture as ConfirmDuplicates.</summary>
    public Func<bool>? ConfirmRetryNeverConfirmed { get; set; }

    public FaxRunSummary? Summary
    {
        get => _summary;
        private set => SetProperty(ref _summary, value);
    }

    /// <summary>V-T65 R5 (Will, verbatim: "the summary should show number
    /// in process and then when it is done show the result") — computed
    /// live from Rows, not from Summary's frozen counts. See
    /// FaxSendSummaryLine's own doc comment.</summary>
    public string SummaryLine => FaxSendSummaryLine.Compute(Rows);

    /// <summary>How many current rows are still Queued/InProcess — drives
    /// the tray tooltip via InProcessCountChanged.</summary>
    public int InProcessCount => Rows.Count(r =>
        r.Status == nameof(FaxLedgerStatus.InProcess) || r.Status == nameof(FaxLedgerStatus.Queued) ||
        r.Status == FaxRunRowSummary.CheckingStatus);

    public ObservableCollection<FaxRunRowSummary> Rows { get; }

    /// <summary>V-T65 R5's Send History section — past batches read back
    /// from fax\runs\*.json (FaxRunHistoryStore), newest first. Reloaded
    /// after every SendAsync/RetryAsync so a just-finished run shows up
    /// immediately without reopening the window.</summary>
    public ObservableCollection<FaxRunSummary> History { get; }

    public ICommand SendCommand { get; }

    public ICommand RetryCommand { get; }

    public void SetChosenFile(string path)
    {
        if (State == FaxSendState.Sending) return;

        FilePath = path;
        OnPropertyChanged(nameof(FileName));
        Rows.Clear();
        Summary = null;
        RejectionMessage = null;
        StatusMessage = null;
        State = FaxSendState.FileChosen;
        StopRefreshIfIdle();
    }

    public async Task SendAsync()
    {
        if (string.IsNullOrWhiteSpace(FilePath)) return;

        State = FaxSendState.Sending;
        Rows.Clear();
        Summary = null;
        RejectionMessage = null;
        StatusMessage = "Sending…";

        // V-T65 R6: read-only (date, vaccine, count) duplicate check
        // BEFORE anything is actually sent — see FaxRunOrchestrator.Preview
        // and FaxDuplicateDetector.
        FaxDuplicateCheckResult preview;
        try
        {
            preview = _orchestrator.Preview(FilePath, _settings.Fax.ColumnMap);
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("FaxSendCoordinator.SendAsync.Preview", ex);
            StatusMessage = $"Couldn't process that file: {ex.Message}";
            State = FaxSendState.FileChosen;
            return;
        }

        var duplicateChoice = FaxDuplicateChoice.SendAll;
        var resendSummary = preview.ResendSummary;
        if (ConfirmResend is not null && (resendSummary.HasDuplicates || resendSummary.HasFailedMatches))
        {
            // Counts-only dialog (+ "View details" link) for already-sent
            // rows and previously failed faxes.
            var decision = ConfirmResend(resendSummary);
            if (decision is null)
            {
                StatusMessage = null;
                State = FaxSendState.FileChosen;
                return;
            }
            duplicateChoice = decision.Value;
        }
        else if (preview.Duplicates.Count > 0)
        {
            var decision = ConfirmDuplicates?.Invoke(preview.Duplicates);
            if (decision is null)
            {
                // Cancelled (or, defensively, no confirmation UI wired at
                // all) — never send duplicates without Will's say-so.
                StatusMessage = null;
                State = FaxSendState.FileChosen;
                return;
            }
            duplicateChoice = decision.Value;
        }

        FaxRunSummary? summary;
        try
        {
            summary = await _orchestrator.RunAsync(FilePath, _settings.Fax, duplicateChoice);
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("FaxSendCoordinator.SendAsync", ex);
            StatusMessage = $"Couldn't process that file: {ex.Message}";
            State = FaxSendState.FileChosen;
            return;
        }

        if (summary is null)
        {
            StatusMessage = "A run is already in progress. Try again in a moment.";
            State = FaxSendState.FileChosen;
            return;
        }

        Summary = summary;

        foreach (var row in summary.Rows)
        {
            Rows.Add(row);
        }

        if (summary.RejectedFiles.Count > 0)
        {
            RejectionMessage = string.Join(" ", summary.RejectedFiles);
        }

        StatusMessage = $"{summary.Sent} sent, {summary.Failed} failed, {summary.SkippedNoFax} skipped (no prescriber fax)";
        if (summary.FailedSameNumber > 0)
        {
            StatusMessage += $", {summary.FailedSameNumber} earlier failed fax{(summary.FailedSameNumber == 1 ? "" : "es")} left failed (same number)";
        }
        State = FaxSendState.Done;
        OnPropertyChanged(nameof(SummaryLine));
        LoadHistory();
        UpdateInProcessCountAndTimer();
    }

    public async Task RetryAsync(FaxRunRowSummary? row)
    {
        if (row is null) return;

        // Still being re-checked: the original may have gone out — never
        // queue a second copy (RetryCommand.CanExecute is already false).
        if (row.Status == FaxRunRowSummary.CheckingStatus) return;

        if (row.NeverConfirmed)
        {
            if (ConfirmRetryNeverConfirmed?.Invoke() != true) return;
        }

        bool succeeded;
        string? failureDetail = null;
        if (string.IsNullOrWhiteSpace(row.EditFaxNumber))
        {
            succeeded = await _orchestrator.RetryFailedAsync(row.LedgerEntryId, _settings.Fax);
        }
        else
        {
            // The row's fax-number box is editable: a changed number is
            // validated + saved (with an audit record) then resent; an
            // unchanged one is a plain retry.
            var result = await _orchestrator.EditNumberAndRetryAsync(
                row.LedgerEntryId, row.EditFaxNumber, Environment.UserName, _settings.Fax);
            if (result.EditStatus == FaxNumberEditStatus.InvalidNumber)
            {
                StatusMessage = $"{result.Message} Nothing was sent for {row.PatientInitials}.";
                return;
            }

            succeeded = result.Sent;
            failureDetail = result.Message;
            var saved = _ledger.Load().FirstOrDefault(e => e.Id == row.LedgerEntryId);
            if (saved is not null)
            {
                row.FaxNumberLast4 = saved.FaxNumberLast4;
                row.EditFaxNumber = FaxNumberNormalizer.ToDisplay(saved.FaxNumber);
            }
        }

        if (succeeded)
        {
            row.NeverConfirmed = false;
            ApplyRowStatus(row, nameof(FaxLedgerStatus.InProcess), null);
            StatusMessage = $"Requeued fax for {row.PatientInitials}.";
        }
        else
        {
            StatusMessage = failureDetail is not null
                ? $"Retry didn't send for {row.PatientInitials} — {failureDetail}"
                : $"Retry didn't send for {row.PatientInitials} — no fax number on file, or Notifyre is still checking the original.";
        }

        OnPropertyChanged(nameof(SummaryLine));
        UpdateInProcessCountAndTimer();
    }

    /// <summary>Forces an immediate ledger re-read/Rows refresh instead of
    /// waiting for the next timer tick — the timer's own handler just calls
    /// this. Public so tests (and, if ever needed, a manual "Refresh"
    /// action) can trigger it deterministically instead of sleeping past a
    /// real DispatcherTimer interval.</summary>
    public void RefreshNow() => RefreshRowsFromLedger();

    /// <summary>Re-reads ledger.json (cheap local file, not a Notifyre
    /// call) and updates any row whose LedgerEntryId's Status/Error has
    /// changed since the last refresh — this is what makes a fax that
    /// FaxRunScheduler's background poll resolved to Sent/Failed show that
    /// in the window without Will having to close and reopen it. Rows with
    /// no LedgerEntryId (a "Skipped (no prescriber fax)" or "Skipped —
    /// already sent" row) are never fax entries and are left alone.</summary>
    private void RefreshRowsFromLedger()
    {
        if (Rows.Count == 0)
        {
            _refreshTimer.Stop();
            return;
        }

        var entries = _ledger.Load().ToDictionary(e => e.Id, e => e);
        var anyRowChanged = false;

        // Index-based (not foreach) deliberately — the body below replaces
        // items in Rows in place (Rows[i] = row), and mutating an
        // ObservableCollection while a foreach enumerator over it is live
        // is exactly the kind of thing that's safest never to rely on.
        for (var i = 0; i < Rows.Count; i++)
        {
            var row = Rows[i];
            if (string.IsNullOrEmpty(row.LedgerEntryId)) continue;
            if (!entries.TryGetValue(row.LedgerEntryId, out var entry)) continue;

            var newStatus = FaxRunRowSummary.StatusFor(entry);
            row.NeverConfirmed = entry.NeverConfirmed;
            if (row.FaxNumberLast4 != entry.FaxNumberLast4) row.FaxNumberLast4 = entry.FaxNumberLast4;
            if (row.Status == newStatus && row.Error == entry.Error) continue;

            ApplyRowStatus(row, newStatus, entry.Error);
            anyRowChanged = true;
        }

        if (anyRowChanged)
        {
            OnPropertyChanged(nameof(SummaryLine));
        }

        UpdateInProcessCountAndTimer(entries.Values);
    }

    /// <summary>V-T65 (Will, 2026-10-20): the one place a visible row's
    /// status changes — FaxRunRowSummary raises PropertyChanged, so the grid
    /// repaints on the UI thread (this runs from the DispatcherTimer tick),
    /// and one log line proves the UI applied it.</summary>
    private static void ApplyRowStatus(FaxRunRowSummary row, string status, string? error)
    {
        row.Status = status;
        row.Error = error;
        AppFileLog.Log($"[FaxUI] row {row.LedgerEntryId} → {status}");
        // Retry's CanExecute reads row.Status — re-query it now that it moved.
        CommandManager.InvalidateRequerySuggested();
    }

    private void UpdateInProcessCountAndTimer(IEnumerable<FaxLedgerEntry>? ledgerEntries = null)
    {
        var current = InProcessCount;
        if (current != _lastInProcessCount)
        {
            _lastInProcessCount = current;
            InProcessCountChanged?.Invoke(this, EventArgs.Empty);
        }

        if (current > 0 || HasRecheckableFailure(ledgerEntries))
        {
            _refreshTimer.Start();
        }
        else
        {
            StopRefreshIfIdle();
        }
    }

    private void StopRefreshIfIdle()
    {
        if (InProcessCount == 0 && !HasRecheckableFailure(null))
        {
            _refreshTimer.Stop();
        }
    }

    /// <summary>True while a visible row is Failed only because the fax
    /// wasn't found yet (FaxLedgerEntry.NotFoundFailure) — the poller keeps
    /// re-checking it, so the refresh timer must keep running to show a
    /// later Sent.</summary>
    private bool HasRecheckableFailure(IEnumerable<FaxLedgerEntry>? ledgerEntries)
    {
        var rowIds = Rows.Where(r => !string.IsNullOrEmpty(r.LedgerEntryId)).Select(r => r.LedgerEntryId).ToHashSet();
        if (rowIds.Count == 0) return false;
        ledgerEntries ??= _ledger.Load();
        return ledgerEntries.Any(e => e.Status == FaxLedgerStatus.Failed && e.NotFoundFailure && rowIds.Contains(e.Id));
    }

    private void LoadHistory()
    {
        try
        {
            var recent = _historyStore.LoadRecent();
            History.Clear();
            foreach (var item in recent)
            {
                History.Add(item);
            }
        }
        catch (Exception ex)
        {
            AppFileLog.LogException("FaxSendCoordinator.LoadHistory", ex);
        }
    }
}

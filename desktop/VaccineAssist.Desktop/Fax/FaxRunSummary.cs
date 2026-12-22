using System.Text.Json.Serialization;
using VaccineAssist.Desktop.Common;

namespace VaccineAssist.Desktop.Fax;

/// <summary>One row of a FaxRunSummary's grid — never a patient's full
/// name (PatientInitials only, matching the ledger/log convention).
/// V-T65 (Will, 2026-10-20: "It sent the fax successfully but didn't change
/// the status in the app"): Status/Error raise PropertyChanged — the grid
/// binds plain CLR properties, and the old "Rows[i] = sameRow" Replace
/// trick does not refresh a DataGrid when the item instance is unchanged,
/// so a poller-resolved Sent never reached the visible row.</summary>
public sealed class FaxRunRowSummary : ObservableObject
{
    /// <summary>Row status text while a "not found" Failed is still being
    /// re-checked (FaxLedgerEntry.NotFoundFailure) — not Failed yet, and
    /// not retryable (the original fax may have gone out).</summary>
    public const string CheckingStatus = "Checking with Notifyre…";

    /// <summary>The row status text for a ledger entry.</summary>
    public static string StatusFor(FaxLedgerEntry entry) =>
        entry.Status == FaxLedgerStatus.Failed && entry.NotFoundFailure
            ? CheckingStatus
            : entry.Status.ToString();

    private string _status = "";
    private string? _error;

    private string _faxNumberLast4 = "";
    private string _editFaxNumber = "";

    public string PatientInitials { get; set; } = "";
    public string PrescriberName { get; set; } = "";

    /// <summary>Last 4 digits of the fax number this row was (or would
    /// have been) sent to — blank for a "Skipped (no prescriber fax)" row,
    /// since there is none (fax-report-layout brief, 2026-09-28).</summary>
    public string FaxNumberLast4
    {
        get => _faxNumberLast4;
        set => SetProperty(ref _faxNumberLast4, value);
    }

    /// <summary>The editable fax-number box on a Failed row (Will, HQ
    /// MSG#2116: "need to be able to edit fax number"). Starts as the
    /// number the fax was sent to; the coordinator saves a changed value
    /// to the ledger entry and resends. In-memory only (never written to
    /// runs\*.json).</summary>
    [JsonIgnore]
    public string EditFaxNumber
    {
        get => _editFaxNumber;
        set => SetProperty(ref _editFaxNumber, value);
    }

    /// <summary>True while this row is a Failed fax whose number can be
    /// edited (not a still-being-re-checked one, not a skipped row).</summary>
    [JsonIgnore]
    public bool CanEditNumber =>
        !string.IsNullOrEmpty(LedgerEntryId)
        && string.Equals(_status, nameof(FaxLedgerStatus.Failed), StringComparison.OrdinalIgnoreCase);

    /// <summary>FaxLedgerStatus.ToString(), or FaxRunOrchestrator.SkippedNoFaxStatus.</summary>
    public string Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(CanEditNumber));
            }
        }
    }

    /// <summary>True for a Failed row whose fax Notifyre never confirmed
    /// within the 2h re-check window — Retry asks first.</summary>
    public bool NeverConfirmed { get; set; }

    public string? Error
    {
        get => _error;
        set => SetProperty(ref _error, value);
    }

    public string LedgerEntryId { get; set; } = "";
}

/// <summary>
/// Will's brief: "write runs\<timestamp>.json summary and show
/// [a results window] (counts: imported rows, patients, sent, in-process,
/// failed, needs-fax-number, with a per-row grid)." Written verbatim to
/// %LocalAppData%\VaccineAssist\fax\runs\<timestamp>.json by
/// FaxRunOrchestrator and bound directly by Views/FaxSendWindow.xaml
/// (V-T65 R4 — replaces the old standalone FaxRunSummaryWindow).
/// </summary>
public sealed class FaxRunSummary
{
    public DateTime RunAtUtc { get; set; }

    /// <summary>RunAtUtc converted to local time — V-T65 R5 follow-up
    /// (coordinator, 2026-09-29): the Send History section's Date column
    /// binds this instead of RunAtUtc directly, since a plain XAML
    /// StringFormat binding has no way to call ToLocalTime() itself and
    /// was showing UTC. Computed, not persisted (JsonIgnore) — always
    /// derived fresh from RunAtUtc, including for an older runs\*.json
    /// file read back that predates this property.</summary>
    [JsonIgnore]
    public DateTime RunAtLocal => RunAtUtc.ToLocalTime();

    /// <summary>File NAME only (never a full path) — V-T65 R5's Send
    /// History section (Views/FaxSendWindow.xaml) lists past batches by
    /// this + RunAtUtc.</summary>
    public string FileName { get; set; } = "";

    public int RowsImported { get; set; }
    public int SkippedRows { get; set; }
    public int PatientsProcessed { get; set; }

    public int Sent { get; set; }
    public int InProcess { get; set; }
    public int Failed { get; set; }

    /// <summary>Rows skipped because the prescriber name and/or a usable
    /// fax number couldn't be resolved (fax-report-layout brief,
    /// 2026-09-28: "Skipped (no prescriber fax)" — never counted as a
    /// failure, and never nagged as an error in the per-row grid).</summary>
    public int SkippedNoFax { get; set; }

    /// <summary>Patient/prescriber groups skipped because Will chose "Send
    /// only new rows" on the duplicate-confirmation dialog and every row in
    /// the group matched an (AdministeredDate, VaccineName) pair already in
    /// FaxFileLedger — V-T65 R6, shown per-row as "Skipped — duplicate of
    /// &lt;date&gt; batch" (see FaxDuplicateDetector).</summary>
    public int SkippedAlreadySent { get; set; }

    /// <summary>Groups whose earlier fax FAILED to the same number the new
    /// report has — not auto-resent, left Failed (edit the number and
    /// resend from the grid).</summary>
    public int FailedSameNumber { get; set; }

    public List<FaxRunRowSummary> Rows { get; set; } = new();

    public List<string> RejectedFiles { get; set; } = new();

    /// <summary>Non-fatal problems the run hit but recovered from (still
    /// produced a full summary/RunCompleted) — e.g. a locked source report
    /// file that couldn't be moved to processed\ after faxes were already
    /// queued (reviewer fix, V-T53). Distinct from RejectedFiles, which
    /// means a whole file was never imported.</summary>
    public List<string> Warnings { get; set; } = new();
}

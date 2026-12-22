namespace VaccineAssist.Desktop.Fax;

public enum FaxFailedMatchKind
{
    /// <summary>A previously FAILED fax for this group went to a different
    /// number than the one the report has now — re-send (normal send path,
    /// to the report's number).</summary>
    NewNumber,

    /// <summary>A previously FAILED fax for this group already tried this
    /// exact number — don't auto-send (it would just fail again, and it
    /// would be a duplicate attempt); it stays failed.</summary>
    SameNumber,
}

public sealed record FaxFailedMatch(
    PatientFaxGroup Group,
    FaxFailedMatchKind Kind,
    string ReportNumber,
    IReadOnlyList<FaxLedgerEntry> Entries);

/// <summary>Result of FaxFailedRetryPlanner.Plan for one report.</summary>
public sealed class FaxFailedRetryPlan
{
    public static readonly FaxFailedRetryPlan Empty = new(Array.Empty<FaxFailedMatch>());

    public FaxFailedRetryPlan(IReadOnlyList<FaxFailedMatch> matches) => Matches = matches;

    public IReadOnlyList<FaxFailedMatch> Matches { get; }

    public int NewNumberCount => Matches.Count(m => m.Kind == FaxFailedMatchKind.NewNumber);
    public int SameNumberCount => Matches.Count(m => m.Kind == FaxFailedMatchKind.SameNumber);
    public bool HasMatches => Matches.Count > 0;

    public FaxFailedMatch? Find(PatientFaxGroup group) =>
        Matches.FirstOrDefault(m => ReferenceEquals(m.Group, group)
            || (m.Group.PatientKey == group.PatientKey && m.Group.PrescriberKey == group.PrescriberKey));
}

/// <summary>
/// Re-upload rule for previously failed faxes (Will, HQ MSG#2116: "if
/// reuploading a report and the fax failed previously, it should be
/// reattempted if the fax number changed"). Pure — no I/O.
///
/// A report group is matched to a failed ledger entry by the same
/// non-patient key the duplicate check uses — (administered date,
/// vaccine) — plus the patient initials + prescriber name the ledger entry
/// already stores (no new patient data is stored). The group's fax number
/// is whatever the NEW report says; the entry's "numbers already tried" are
/// its current number plus every old number in its edit history. If the
/// report's number was already tried, the group is left failed (SameNumber);
/// otherwise it is re-sent to the report's number (NewNumber).
/// </summary>
public static class FaxFailedRetryPlanner
{
    /// <summary>"yyyy-MM-dd|VACCINE" — FaxDuplicateDetector.KeyFor as one string.</summary>
    public static string KeyFor(ImmunizationRecord record)
    {
        var (date, vaccine) = FaxDuplicateDetector.KeyFor(record);
        return $"{date}|{vaccine}";
    }

    /// <summary>Comparable form of a fax number (E.164, so "1" prefix /
    /// punctuation never makes the same number look different); falls
    /// back to the digits for something invalid.</summary>
    public static string Canonical(string? number) =>
        FaxNumberNormalizer.ToE164OrNull(number) ?? FaxNumberNormalizer.StripToDigits(number);

    public static FaxFailedRetryPlan Plan(IEnumerable<PatientFaxGroup> groups, IReadOnlyList<FaxLedgerEntry> ledger)
    {
        var candidates = ledger.Where(IsCandidate).ToList();
        if (candidates.Count == 0) return FaxFailedRetryPlan.Empty;

        var matches = new List<FaxFailedMatch>();
        foreach (var group in groups)
        {
            // A group with no prescriber name or no usable report number is
            // skipped by the normal run ("Skipped (no prescriber fax)") —
            // nothing to compare.
            if (string.IsNullOrWhiteSpace(group.PrescriberName)) continue;
            var reportNumber = FaxNumberNormalizer.ToDialableOrNull(group.PrescriberFaxFromReport);
            if (reportNumber is null) continue;

            var groupKeys = group.Records.Select(KeyFor).ToHashSet();
            var matched = candidates.Where(e => Matches(e, group, groupKeys)).ToList();
            if (matched.Count == 0) continue;

            var reportCanonical = Canonical(reportNumber);
            var alreadyTried = matched.Any(e => TriedNumbers(e).Contains(reportCanonical));
            matches.Add(new FaxFailedMatch(
                group,
                alreadyTried ? FaxFailedMatchKind.SameNumber : FaxFailedMatchKind.NewNumber,
                reportNumber,
                matched));
        }

        return matches.Count == 0 ? FaxFailedRetryPlan.Empty : new FaxFailedRetryPlan(matches);
    }

    /// <summary>A Failed entry that is final (not a "not found yet" one the
    /// poller is still re-checking, unless that check already ended) and
    /// not already replaced by a later send.</summary>
    private static bool IsCandidate(FaxLedgerEntry e) =>
        e.Status == FaxLedgerStatus.Failed
        && (!e.NotFoundFailure || e.NeverConfirmed)
        && string.IsNullOrEmpty(e.SupersededByEntryId);

    private static bool Matches(FaxLedgerEntry entry, PatientFaxGroup group, HashSet<string> groupKeys)
    {
        if (!string.Equals(entry.PatientInitials, group.PatientInitials, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals((entry.PrescriberName ?? "").Trim(), (group.PrescriberName ?? "").Trim(),
                StringComparison.OrdinalIgnoreCase)) return false;
        // Entries written before RecordKeys existed match on initials +
        // prescriber alone.
        return entry.RecordKeys.Count == 0 || entry.RecordKeys.Any(groupKeys.Contains);
    }

    private static HashSet<string> TriedNumbers(FaxLedgerEntry e)
    {
        var tried = new HashSet<string> { Canonical(e.FaxNumber) };
        foreach (var edit in e.NumberEdits)
        {
            tried.Add(Canonical(edit.OldFaxNumber));
            tried.Add(Canonical(edit.NewFaxNumber));
        }
        return tried;
    }
}

/// <summary>What the resend-confirmation dialog shows: counts only, plus
/// the detail lines behind a "View details" link — never per-row detail
/// inside the dialog itself.</summary>
public sealed record FaxResendSummary(
    int DuplicateRows,
    IReadOnlyList<string> DuplicateDetailLines,
    int FailedNewNumber,
    int FailedSameNumber,
    IReadOnlyList<string> FailedDetailLines)
{
    public bool HasDuplicates => DuplicateRows > 0;
    public bool HasFailedMatches => FailedNewNumber + FailedSameNumber > 0;

    public static FaxResendSummary From(
        IReadOnlyList<FaxDuplicateMatch> duplicates, FaxFailedRetryPlan plan)
    {
        var duplicateLines = duplicates
            .Select(d => $"{FormatDate(d.AdministeredDate)} — {d.VaccineName} — " +
                $"{d.PreviouslySentCount} row{(d.PreviouslySentCount == 1 ? "" : "s")} already sent on {d.PreviouslySentRunAtUtc.ToLocalTime():MM/dd/yyyy}")
            .ToList();

        var failedLines = plan.Matches
            .Select(m =>
            {
                var who = $"{m.Group.PatientInitials} — {m.Group.PrescriberName} — fax ending {FaxNumberNormalizer.Last4(m.ReportNumber)}";
                return m.Kind == FaxFailedMatchKind.NewNumber
                    ? $"{who}: failed before, will be resent to this new number"
                    : $"{who}: failed before to this same number, stays failed (edit the number in the results to resend)";
            })
            .ToList();

        return new FaxResendSummary(
            duplicates.Sum(d => d.NewCount), duplicateLines,
            plan.NewNumberCount, plan.SameNumberCount, failedLines);
    }

    /// <summary>Count-summary lines, e.g. "12 rows already faxed" /
    /// "3 failed faxes will be resent to new numbers" / "2 failed faxes
    /// have the same number and will stay failed".</summary>
    public IReadOnlyList<string> SummaryLines()
    {
        var lines = new List<string>();
        if (DuplicateRows > 0)
        {
            lines.Add($"{DuplicateRows} row{(DuplicateRows == 1 ? "" : "s")} already faxed");
        }
        if (FailedNewNumber > 0)
        {
            lines.Add($"{FailedNewNumber} failed fax{(FailedNewNumber == 1 ? "" : "es")} will be resent to new numbers");
        }
        if (FailedSameNumber > 0)
        {
            lines.Add($"{FailedSameNumber} failed fax{(FailedSameNumber == 1 ? "" : "es")} " +
                $"{(FailedSameNumber == 1 ? "has" : "have")} the same number and will stay failed");
        }
        return lines;
    }

    public IReadOnlyList<string> DetailLines() => DuplicateDetailLines.Concat(FailedDetailLines).ToList();

    private static string FormatDate(string administeredDateYyyyMmDd) =>
        DateOnly.TryParse(administeredDateYyyyMmDd, out var date) ? date.ToString("MM/dd/yyyy") : administeredDateYyyyMmDd;
}

namespace VaccineAssist.Desktop.Fax;

public enum FaxNumberEditStatus
{
    /// <summary>Number changed and the edit was recorded on the entry.</summary>
    Edited,

    /// <summary>The new number is the same as the current one — nothing
    /// recorded; the caller just retries to the current number.</summary>
    Unchanged,

    /// <summary>Not a valid 10-digit (or 1 + 10) fax number.</summary>
    InvalidNumber,

    /// <summary>The entry doesn't exist, isn't Failed, is still being
    /// re-checked (NotFoundFailure), or was superseded by a later send.</summary>
    NotEditable,
}

public sealed record FaxNumberEditResult(FaxNumberEditStatus Status, string? NewNumber);

/// <summary>
/// Pure logic for editing the fax number of a FAILED ledger entry (no UI,
/// no I/O — the caller saves the ledger). Validation is
/// FaxNumberNormalizer's, the same rule the Settings fax-number inputs use.
/// The audit record (old number, new number, when, who) lives on the
/// ledger entry itself (FaxLedgerEntry.NumberEdits). The source report has
/// no other record of the number (the prescriber-fax directory was
/// removed in V-T65), so no other record needs updating.
/// </summary>
public static class FaxNumberEditor
{
    public static bool IsEditable(FaxLedgerEntry? entry) =>
        entry is not null
        && entry.Status == FaxLedgerStatus.Failed
        && !entry.NotFoundFailure
        && string.IsNullOrEmpty(entry.SupersededByEntryId);

    public static FaxNumberEditResult TryEdit(
        FaxLedgerEntry? entry, string? newNumberRaw, string editedBy, DateTime nowUtc)
    {
        if (!IsEditable(entry)) return new FaxNumberEditResult(FaxNumberEditStatus.NotEditable, null);

        var newNumber = FaxNumberNormalizer.ToDialableOrNull(newNumberRaw);
        if (newNumber is null) return new FaxNumberEditResult(FaxNumberEditStatus.InvalidNumber, null);

        var oldNumber = entry!.FaxNumber;
        if (FaxFailedRetryPlanner.Canonical(oldNumber) == FaxFailedRetryPlanner.Canonical(newNumber))
        {
            return new FaxNumberEditResult(FaxNumberEditStatus.Unchanged, oldNumber);
        }

        entry.NumberEdits.Add(new FaxNumberEdit
        {
            OldFaxNumber = oldNumber,
            NewFaxNumber = newNumber,
            EditedAtUtc = nowUtc,
            EditedBy = editedBy,
        });
        entry.FaxNumber = newNumber;
        entry.FaxNumberLast4 = FaxNumberNormalizer.Last4(newNumber);
        return new FaxNumberEditResult(FaxNumberEditStatus.Edited, newNumber);
    }
}

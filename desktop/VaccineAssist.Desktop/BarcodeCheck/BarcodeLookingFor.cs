namespace VaccineAssist.Desktop.BarcodeCheck;

/// <summary>
/// The "Looking for a particular bag?" barcodes (Will, 2026-12-10,
/// MSG#1855): the pharmacist types one or more barcodes separated by
/// commas; a scan of any of them gets its own sound and highlight. Entries
/// are split on commas, trimmed, blanks ignored, and matched with the same
/// normalisation as the list match (BarcodeMatcher.ToKey: trimmed digits,
/// leading zeros ignored; anything that is not purely digits never
/// matches). Held in memory only; never saved, uploaded, or logged.
/// </summary>
public sealed class BarcodeLookingFor
{
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

    /// <summary>Distinct barcodes held (after leading zeros are ignored).</summary>
    public int Count => _keys.Count;

    public bool IsEmpty => _keys.Count == 0;

    /// <summary>Splits comma-separated text into trimmed, non-blank entries,
    /// dropping exact repeats (first occurrence kept, order preserved).</summary>
    public static IReadOnlyList<string> Parse(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in text.Split(','))
        {
            var entry = part.Trim();
            if (entry.Length > 0 && seen.Add(entry))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    /// <summary>Replaces the held barcodes with those in the typed text.</summary>
    public void Set(string? text)
    {
        _keys.Clear();
        foreach (var entry in Parse(text))
        {
            var key = BarcodeMatcher.ToKey(entry);
            if (key is not null)
            {
                _keys.Add(key);
            }
        }
    }

    public void Clear() => _keys.Clear();

    /// <summary>True when the scanned text is one of the barcodes being
    /// looked for (same rules as BarcodeMatcher.Contains).</summary>
    public bool Contains(string? scanned)
    {
        var key = BarcodeMatcher.ToKey(scanned);
        return key is not null && _keys.Contains(key);
    }
}

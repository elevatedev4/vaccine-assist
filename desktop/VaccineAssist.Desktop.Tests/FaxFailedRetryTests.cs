using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VaccineAssist.Desktop.Fax;
using Xunit;

namespace VaccineAssist.Desktop.Tests;

/// <summary>HQ MSG#2116 (Will): edit the number on failed faxes, retry a
/// failed fax on re-upload when the number changed, and show only a count
/// summary in the resend dialog. Synthetic data only; the fax provider is
/// FakeFaxClient (never Notifyre).</summary>
public class FaxFailedRetryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _inputDir;
    private readonly string _faxRootDir;

    public FaxFailedRetryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "vaccine-assist-tests", Guid.NewGuid().ToString("n"));
        _inputDir = Path.Combine(_tempDir, "input");
        _faxRootDir = Path.Combine(_tempDir, "fax");
        Directory.CreateDirectory(_inputDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private FaxRunOrchestrator MakeOrchestrator(out FakeFaxClient faxClient, out FaxLedger ledger)
    {
        faxClient = new FakeFaxClient();
        ledger = new FaxLedger(Path.Combine(_tempDir, "ledger.json"));
        var fileLedger = new FaxFileLedger(Path.Combine(_tempDir, "sent-files.json"));
        return new FaxRunOrchestrator(
            new ReportImporter(), new StubPdfBuilder(), faxClient, ledger, _faxRootDir, fileLedger);
    }

    /// <summary>These tests are about which faxes get queued, not PDF
    /// layout — a tiny fixed PDF-ish payload keeps them fast.</summary>
    private sealed class StubPdfBuilder : IVaccineRecordPdfBuilder
    {
        public VaccinePdfResult Build(PatientFaxGroup group, FaxSettings faxSettings, string resolvedFaxNumber) =>
            new(new byte[] { 0x25, 0x50, 0x44, 0x46 }, 1);
    }

    private static FaxSettings MakeSettings() => new()
    {
        PharmacyName = "Test Pharmacy",
        PharmacyPhone = "5555550100",
        PharmacyFax = "5555550101",
        SenderEmail = "sender@example.com",
    };

    private string WriteReport(string fileName, string prescriberFax)
    {
        var path = Path.Combine(_inputDir, fileName);
        File.WriteAllText(path,
            "Patient Full Name Last then First,Patient Date of Birth,Dispensed Item Name,Immunization Administered On,Primary Care Prescriber,Primary Care Prescriber Fax\n" +
            $"\"Patient, Test\",1980-01-15,Flu,2026-09-01,Dr. Synthetic,{prescriberFax}\n");
        return path;
    }

    private static FaxLedgerEntry FailedEntry(string number, params string[] recordKeys) => new()
    {
        PatientInitials = "TP",
        PrescriberName = "Dr. Synthetic",
        FaxNumber = number,
        FaxNumberLast4 = FaxNumberNormalizer.Last4(number),
        Status = FaxLedgerStatus.Failed,
        Error = "synthetic failure",
        // A vendor fax id means the vendor took the fax and it failed at
        // the destination (busy / no answer); no id = queue failure.
        FaxId = "synthetic-fax-id",
        RecordKeys = recordKeys.ToList(),
    };

    /// <summary>Simulates the receipt poller reporting a destination
    /// failure for the (single) in-process ledger entry that has this
    /// fax number — the entry keeps its vendor fax id.</summary>
    private static string MarkDeliveryFailed(FaxLedger ledger, string number)
    {
        var entries = ledger.Load();
        var entry = entries.Single(e => e.FaxNumber == number && string.IsNullOrEmpty(e.SupersededByEntryId));
        Assert.False(string.IsNullOrEmpty(entry.FaxId));
        entry.Status = FaxLedgerStatus.Failed;
        entry.Error = "busy (synthetic)";
        ledger.Save(entries);
        return entry.Id;
    }

    private string WriteReportFor(string fileName, string prescriberName, string prescriberFax)
    {
        var path = Path.Combine(_inputDir, fileName);
        File.WriteAllText(path,
            "Patient Full Name Last then First,Patient Date of Birth,Dispensed Item Name,Immunization Administered On,Primary Care Prescriber,Primary Care Prescriber Fax\n" +
            $"\"Other, Someone\",1975-05-05,Flu,2026-09-02,{prescriberName},{prescriberFax}\n");
        return path;
    }

    // ---- Criterion 1: edit the number on a failed fax -------------------

    [Fact]
    public void EditRecordsOldNumberNewNumberWhoAndWhen()
    {
        var entry = FailedEntry("5555550200");
        var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

        var result = FaxNumberEditor.TryEdit(entry, "(555) 555-0300", "synthetic-user", now);

        Assert.Equal(FaxNumberEditStatus.Edited, result.Status);
        Assert.Equal("5555550300", entry.FaxNumber);
        Assert.Equal("0300", entry.FaxNumberLast4);
        var edit = Assert.Single(entry.NumberEdits);
        Assert.Equal("5555550200", edit.OldFaxNumber);
        Assert.Equal("5555550300", edit.NewFaxNumber);
        Assert.Equal("synthetic-user", edit.EditedBy);
        Assert.Equal(now, edit.EditedAtUtc);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("555555020")]
    [InlineData("not a number")]
    public void InvalidNumberIsRejectedAndNothingChanges(string bad)
    {
        var entry = FailedEntry("5555550200");

        var result = FaxNumberEditor.TryEdit(entry, bad, "u", DateTime.UtcNow);

        Assert.Equal(FaxNumberEditStatus.InvalidNumber, result.Status);
        Assert.Equal("5555550200", entry.FaxNumber);
        Assert.Empty(entry.NumberEdits);
    }

    [Fact]
    public void UnchangedNumberRecordsNoEdit()
    {
        var entry = FailedEntry("5555550200");

        var result = FaxNumberEditor.TryEdit(entry, "1-555-555-0200", "u", DateTime.UtcNow);

        Assert.Equal(FaxNumberEditStatus.Unchanged, result.Status);
        Assert.Empty(entry.NumberEdits);
    }

    [Fact]
    public void OnlyAFinalFailedEntryIsEditable()
    {
        var sent = FailedEntry("5555550200");
        sent.Status = FaxLedgerStatus.Sent;
        var recheck = FailedEntry("5555550200");
        recheck.NotFoundFailure = true;
        var superseded = FailedEntry("5555550200");
        superseded.SupersededByEntryId = "later";

        Assert.Equal(FaxNumberEditStatus.NotEditable, FaxNumberEditor.TryEdit(sent, "5555550300", "u", DateTime.UtcNow).Status);
        Assert.Equal(FaxNumberEditStatus.NotEditable, FaxNumberEditor.TryEdit(recheck, "5555550300", "u", DateTime.UtcNow).Status);
        Assert.Equal(FaxNumberEditStatus.NotEditable, FaxNumberEditor.TryEdit(superseded, "5555550300", "u", DateTime.UtcNow).Status);
        Assert.Equal(FaxNumberEditStatus.NotEditable, FaxNumberEditor.TryEdit(null, "5555550300", "u", DateTime.UtcNow).Status);
    }

    [Fact]
    public async Task EditAndRetryResendsToTheNewNumberAndPersistsTheAudit()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        faxClient.QueueResults.Enqueue(new FaxQueueResult(false, null, "busy"));
        await orchestrator.RunAsync(WriteReport("r.csv", "5555550200"), MakeSettings());
        var failed = Assert.Single(ledger.Load());
        Assert.Equal(FaxLedgerStatus.Failed, failed.Status);

        var result = await orchestrator.EditNumberAndRetryAsync(failed.Id, "5555550300", "synthetic-user", MakeSettings());

        Assert.True(result.Sent);
        Assert.Equal(2, faxClient.QueuedRequests.Count);
        Assert.Equal("5555550300", faxClient.QueuedRequests[1].ToFaxNumber);
        var saved = Assert.Single(ledger.Load());
        Assert.Equal("5555550300", saved.FaxNumber);
        Assert.Equal(FaxLedgerStatus.InProcess, saved.Status);
        var edit = Assert.Single(saved.NumberEdits);
        Assert.Equal("5555550200", edit.OldFaxNumber);
        Assert.Equal("5555550300", edit.NewFaxNumber);
        Assert.Equal("synthetic-user", edit.EditedBy);
    }

    [Fact]
    public async Task EditAndRetryWithAnInvalidNumberSendsNothing()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        faxClient.QueueResults.Enqueue(new FaxQueueResult(false, null, "busy"));
        await orchestrator.RunAsync(WriteReport("r.csv", "5555550200"), MakeSettings());
        var failed = Assert.Single(ledger.Load());

        var result = await orchestrator.EditNumberAndRetryAsync(failed.Id, "123", "u", MakeSettings());

        Assert.False(result.Sent);
        Assert.Equal(FaxNumberEditStatus.InvalidNumber, result.EditStatus);
        Assert.Single(faxClient.QueuedRequests); // only the original attempt
        Assert.Equal("5555550200", Assert.Single(ledger.Load()).FaxNumber);
    }

    // ---- Criterion 3: re-upload retries a failed fax only for a new number

    [Fact]
    public async Task ReuploadWithAChangedNumberResendsTheFailedFaxAndSupersedesTheOldEntry()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        await orchestrator.RunAsync(WriteReport("r1.csv", "5555550200"), MakeSettings());
        MarkDeliveryFailed(ledger, "5555550200"); // vendor took it, failed at the destination

        var summary = await orchestrator.RunAsync(WriteReport("r2.csv", "5555550300"), MakeSettings());

        Assert.Equal(2, faxClient.QueuedRequests.Count);
        Assert.Equal("5555550300", faxClient.QueuedRequests[1].ToFaxNumber);
        Assert.Equal(0, summary!.FailedSameNumber);
        var entries = ledger.Load();
        Assert.Equal(2, entries.Count);
        var old = entries.Single(e => e.FaxNumber == "5555550200");
        var current = entries.Single(e => e.FaxNumber == "5555550300");
        Assert.Equal(current.Id, old.SupersededByEntryId);
        Assert.Equal(FaxLedgerStatus.Failed, old.Status);
    }

    [Fact]
    public async Task ReuploadWithTheSameNumberDoesNotResendAndStaysFailed()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        await orchestrator.RunAsync(WriteReport("r1.csv", "5555550200"), MakeSettings());
        MarkDeliveryFailed(ledger, "5555550200"); // no answer at the destination

        var summary = await orchestrator.RunAsync(WriteReport("r2.csv", "(555) 555-0200"), MakeSettings());

        Assert.Single(faxClient.QueuedRequests); // no second attempt
        Assert.Equal(1, summary!.FailedSameNumber);
        var entry = Assert.Single(ledger.Load());
        Assert.Equal(FaxLedgerStatus.Failed, entry.Status);
        Assert.Null(entry.SupersededByEntryId);
        var row = Assert.Single(summary.Rows);
        Assert.Equal(entry.Id, row.LedgerEntryId);
        Assert.Equal("Failed", row.Status);
    }

    [Fact]
    public async Task ReuploadAfterAnEditToTheReportsNumberDoesNotSendTheSameNumberTwice()
    {
        // 0200 failed; edited to 0300 (also failed); a re-upload that still
        // says 0200 must not retry a number already tried.
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        await orchestrator.RunAsync(WriteReport("r1.csv", "5555550200"), MakeSettings());
        var id = MarkDeliveryFailed(ledger, "5555550200");
        await orchestrator.EditNumberAndRetryAsync(id, "5555550300", "u", MakeSettings());
        MarkDeliveryFailed(ledger, "5555550300");
        Assert.Equal(2, faxClient.QueuedRequests.Count);

        var summary = await orchestrator.RunAsync(WriteReport("r2.csv", "5555550200"), MakeSettings());

        Assert.Equal(2, faxClient.QueuedRequests.Count);
        Assert.Equal(1, summary!.FailedSameNumber);
    }

    [Fact]
    public async Task ReuploadOfSuccessfullySentFaxesIsUnchanged()
    {
        // Criterion 5: no failed fax involved, so the failed-retry logic
        // doesn't touch the run (a new group sends exactly as before).
        var orchestrator = MakeOrchestrator(out var faxClient, out _);

        var summary = await orchestrator.RunAsync(WriteReport("r1.csv", "5555550200"), MakeSettings());

        Assert.Single(faxClient.QueuedRequests);
        Assert.Equal(0, summary!.FailedSameNumber);
    }

    [Fact]
    public async Task VendorQueueFailureWithTheSameNumberIsRetriedOnReimport()
    {
        // Existing behaviour that must stay: the fax never reached the
        // vendor/destination (queue failure, no vendor fax id) so
        // re-importing the same report retries it, same number.
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        faxClient.QueueResults.Enqueue(new FaxQueueResult(false, null, "vendor 503"));
        await orchestrator.RunAsync(WriteReport("r1.csv", "5555550200"), MakeSettings());

        var summary = await orchestrator.RunAsync(WriteReport("r2.csv", "5555550200"), MakeSettings());

        Assert.Equal(2, faxClient.QueuedRequests.Count);
        Assert.Equal("5555550200", faxClient.QueuedRequests[1].ToFaxNumber);
        Assert.Equal(0, summary!.FailedSameNumber);
        Assert.Equal(2, ledger.Load().Count);
    }

    [Fact]
    public async Task DestinationFailureWithTheSameNumberIsNotRetriedButAQueueFailureIs()
    {
        // Both kinds side by side, two different groups in one report.
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        await orchestrator.RunAsync(WriteReport("a1.csv", "5555550200"), MakeSettings());   // group 1: reaches vendor
        MarkDeliveryFailed(ledger, "5555550200");
        faxClient.QueueResults.Enqueue(new FaxQueueResult(false, null, "vendor 503"));
        await orchestrator.RunAsync(WriteReportFor("b1.csv", "Dr. Other", "5555550400"), MakeSettings()); // group 2: queue failure
        Assert.Equal(2, faxClient.QueuedRequests.Count);

        var both = Path.Combine(_inputDir, "both.csv");
        File.WriteAllText(both,
            "Patient Full Name Last then First,Patient Date of Birth,Dispensed Item Name,Immunization Administered On,Primary Care Prescriber,Primary Care Prescriber Fax\n" +
            "\"Patient, Test\",1980-01-15,Flu,2026-09-01,Dr. Synthetic,5555550200\n" +
            "\"Other, Someone\",1975-05-05,Flu,2026-09-02,Dr. Other,5555550400\n");
        var summary = await orchestrator.RunAsync(both, MakeSettings());

        Assert.Equal(1, summary!.FailedSameNumber);
        Assert.Equal(3, faxClient.QueuedRequests.Count);
        Assert.Equal("5555550400", faxClient.QueuedRequests[2].ToFaxNumber);

        var preview = orchestrator.Preview(both, MakeSettings().ColumnMap);
        Assert.Equal(1, preview.FailedRetryPlan.SameNumberCount);
    }

    [Fact]
    public async Task LegacyFailedEntryWithoutRecordKeysNeverBlocksASend()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        var legacy = FailedEntry("5555550200"); // no RecordKeys, vendor attempted
        ledger.Save(new System.Collections.Generic.List<FaxLedgerEntry> { legacy });

        var summary = await orchestrator.RunAsync(WriteReport("r.csv", "5555550200"), MakeSettings());

        Assert.Single(faxClient.QueuedRequests);
        Assert.Equal(0, summary!.FailedSameNumber);
        Assert.False(FaxFailedRetryPlanner.Plan(
            new[] { Group("5555550200") }, new[] { legacy }).HasMatches);
    }

    [Fact]
    public async Task ABAGoingBackToATriedNumberDoesNotSendItAgain()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        await orchestrator.RunAsync(WriteReport("r1.csv", "5555550200"), MakeSettings()); // A
        MarkDeliveryFailed(ledger, "5555550200");
        await orchestrator.RunAsync(WriteReport("r2.csv", "5555550300"), MakeSettings()); // B (supersedes A's entry)
        MarkDeliveryFailed(ledger, "5555550300");
        Assert.Equal(2, faxClient.QueuedRequests.Count);

        var summary = await orchestrator.RunAsync(WriteReport("r3.csv", "5555550200"), MakeSettings()); // A again

        Assert.Equal(2, faxClient.QueuedRequests.Count);
        Assert.Equal(1, summary!.FailedSameNumber);
        // The row points at the live (editable) entry, not the superseded one.
        var row = Assert.Single(summary.Rows);
        Assert.Equal("5555550300", ledger.Load().Single(e => e.Id == row.LedgerEntryId).FaxNumber);
    }

    [Fact]
    public async Task SuccessfulEditResendIsRecordedSoReuploadWarnsAndSendOnlyNewSkipsIt()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        faxClient.QueueResults.Enqueue(new FaxQueueResult(false, null, "vendor 503"));
        var report = WriteReport("r1.csv", "5555550200");
        await orchestrator.RunAsync(report, MakeSettings());
        var id = Assert.Single(ledger.Load()).Id;
        // A failed queue is never recorded as sent, so nothing to warn about yet.
        Assert.Empty(orchestrator.Preview(report, MakeSettings().ColumnMap).Duplicates);

        var result = await orchestrator.EditNumberAndRetryAsync(id, "5555550300", "u", MakeSettings());
        Assert.True(result.Sent);

        // Re-uploading the same report now warns (no silent second send)...
        var preview = orchestrator.Preview(report, MakeSettings().ColumnMap);
        Assert.Single(preview.Duplicates);
        // ...and "send only new rows" sends nothing.
        await orchestrator.RunAsync(report, MakeSettings(), FaxDuplicateChoice.SendOnlyNew);
        Assert.Equal(2, faxClient.QueuedRequests.Count);
    }

    [Fact]
    public async Task SuccessfulPlainRetryIsRecordedToo()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        faxClient.QueueResults.Enqueue(new FaxQueueResult(false, null, "vendor 503"));
        var report = WriteReport("r1.csv", "5555550200");
        await orchestrator.RunAsync(report, MakeSettings());
        var id = Assert.Single(ledger.Load()).Id;

        Assert.True(await orchestrator.RetryFailedAsync(id, MakeSettings()));

        Assert.Single(orchestrator.Preview(report, MakeSettings().ColumnMap).Duplicates);
    }

    [Fact]
    public async Task EditResendWaitsForARunInProgressAndKeepsItsAuditRecord()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        faxClient.QueueResults.Enqueue(new FaxQueueResult(false, null, "vendor 503"));
        await orchestrator.RunAsync(WriteReport("r1.csv", "5555550200"), MakeSettings());
        var failedId = Assert.Single(ledger.Load()).Id;

        // A second run (a different group) is held mid-queue; it has
        // already loaded the ledger, so a lock-free edit would be lost
        // when the run saves.
        var hold = new TaskCompletionSource<bool>();
        faxClient.HoldNextQueueUntil = hold;
        var run = orchestrator.RunAsync(WriteReportFor("r2.csv", "Dr. Other", "5555550400"), MakeSettings());
        while (faxClient.QueuedRequests.Count < 2) await Task.Delay(10);

        var edit = orchestrator.EditNumberAndRetryAsync(failedId, "5555550300", "u", MakeSettings());
        await Task.Delay(200);
        Assert.False(edit.IsCompleted);
        Assert.Equal(2, faxClient.QueuedRequests.Count);

        hold.SetResult(true);
        await run;
        var editResult = await edit;

        Assert.True(editResult.Sent);
        var entries = ledger.Load();
        Assert.Equal(2, entries.Count);
        var edited = entries.Single(e => e.Id == failedId);
        Assert.Equal("5555550300", edited.FaxNumber);
        Assert.Equal(FaxLedgerStatus.InProcess, edited.Status);
        Assert.Single(edited.NumberEdits);
    }

    [Fact]
    public async Task FailedEditResendReportsTheProviderError()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        faxClient.QueueResults.Enqueue(new FaxQueueResult(false, null, "first"));
        await orchestrator.RunAsync(WriteReport("r1.csv", "5555550200"), MakeSettings());
        var id = Assert.Single(ledger.Load()).Id;
        faxClient.QueueResults.Enqueue(new FaxQueueResult(false, null, "provider said no"));

        var result = await orchestrator.EditNumberAndRetryAsync(id, "5555550300", "u", MakeSettings());

        Assert.False(result.Sent);
        Assert.Contains("provider said no", result.Message);
    }

    [Fact]
    public async Task EditThatFailsAtQueueTimeDropsTheOldFaxIdSoReuploadRetries()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out var ledger);
        await orchestrator.RunAsync(WriteReport("r1.csv", "5555550200"), MakeSettings());
        var id = MarkDeliveryFailed(ledger, "5555550200"); // has a vendor fax id
        faxClient.QueueResults.Enqueue(new FaxQueueResult(false, null, "vendor 503"));

        var edit = await orchestrator.EditNumberAndRetryAsync(id, "5555550300", "u", MakeSettings());
        Assert.False(edit.Sent);
        Assert.True(string.IsNullOrEmpty(ledger.Load().Single(e => e.Id == id).FaxId));

        // Re-uploading to the edited number is a queue failure, not a
        // destination failure: it is retried rather than staying failed.
        var summary = await orchestrator.RunAsync(WriteReport("r2.csv", "5555550300"), MakeSettings());

        Assert.Equal(3, faxClient.QueuedRequests.Count);
        Assert.Equal("5555550300", faxClient.QueuedRequests[2].ToFaxNumber);
        Assert.Equal(0, summary!.FailedSameNumber);
    }

    // ---- Planner matching ------------------------------------------------

    private static PatientFaxGroup Group(string fax, string vaccine = "Flu", string date = "2026-09-01", string prescriber = "Dr. Synthetic") =>
        FaxGrouping.GroupByPatientAndPrescriber(new[]
        {
            new ImmunizationRecord
            {
                PatientFirstName = "Test", PatientLastName = "Patient",
                VaccineName = vaccine, AdministeredDate = DateOnly.Parse(date),
                PrescriberName = prescriber, PrescriberFax = fax,
            },
        }).Single();

    [Fact]
    public void PlannerDifferentNumberIsNewNumberSameNumberIsSameNumber()
    {
        var ledger = new[] { FailedEntry("5555550200", "2026-09-01|FLU") };

        var differing = FaxFailedRetryPlanner.Plan(new[] { Group("5555550300") }, ledger);
        var same = FaxFailedRetryPlanner.Plan(new[] { Group("5555550200") }, ledger);

        Assert.Equal(FaxFailedMatchKind.NewNumber, Assert.Single(differing.Matches).Kind);
        Assert.Equal(FaxFailedMatchKind.SameNumber, Assert.Single(same.Matches).Kind);
    }

    [Fact]
    public void PlannerIgnoresDifferentVaccineDateSupersededAndNonFailedEntries()
    {
        var otherDate = FailedEntry("5555550200", "2026-08-01|FLU");
        var superseded = FailedEntry("5555550200", "2026-09-01|FLU");
        superseded.SupersededByEntryId = "x";
        var inProcess = FailedEntry("5555550200", "2026-09-01|FLU");
        inProcess.Status = FaxLedgerStatus.InProcess;

        var plan = FaxFailedRetryPlanner.Plan(new[] { Group("5555550300") }, new[] { otherDate, superseded, inProcess });

        Assert.False(plan.HasMatches);
    }

    [Fact]
    public void PlannerSkipsGroupsWithNoUsableReportNumber()
    {
        var plan = FaxFailedRetryPlanner.Plan(new[] { Group("") }, new[] { FailedEntry("5555550200", "2026-09-01|FLU") });

        Assert.False(plan.HasMatches);
    }

    // ---- Criterion 4: count-only summary --------------------------------

    [Fact]
    public void ResendSummaryIsCountLinesWithDetailsKeptSeparate()
    {
        var plan = new FaxFailedRetryPlan(new[]
        {
            new FaxFailedMatch(Group("5555550300"), FaxFailedMatchKind.NewNumber, "5555550300", new[] { FailedEntry("5555550200") }),
            new FaxFailedMatch(Group("5555550400"), FaxFailedMatchKind.NewNumber, "5555550400", new[] { FailedEntry("5555550200") }),
            new FaxFailedMatch(Group("5555550200"), FaxFailedMatchKind.SameNumber, "5555550200", new[] { FailedEntry("5555550200") }),
        });
        var duplicates = new[]
        {
            new FaxDuplicateMatch("2026-09-01", "Flu", 12, 12, new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc)),
        };

        var summary = FaxResendSummary.From(duplicates, plan);
        var lines = summary.SummaryLines();

        Assert.Equal(3, lines.Count);
        Assert.Equal("12 rows already faxed", lines[0]);
        Assert.Equal("2 failed faxes will be resent to new numbers", lines[1]);
        Assert.Equal("1 failed fax has the same number and failed at the destination, so will stay failed", lines[2]);
        // No patient/prescriber/vaccine detail in the summary lines...
        Assert.DoesNotContain(lines, l => l.Contains("Flu") || l.Contains("TP") || l.Contains("Synthetic"));
        // ...it is behind the "View details" list.
        Assert.Equal(4, summary.DetailLines().Count);
    }

    [Fact]
    public void ResendSummaryWithNothingToReportHasNoLines()
    {
        var summary = FaxResendSummary.From(Array.Empty<FaxDuplicateMatch>(), FaxFailedRetryPlan.Empty);

        Assert.False(summary.HasDuplicates);
        Assert.False(summary.HasFailedMatches);
        Assert.Empty(summary.SummaryLines());
    }

    [Fact]
    public async Task PreviewReportsFailedMatchesWithoutSendingAnything()
    {
        var orchestrator = MakeOrchestrator(out var faxClient, out _);
        faxClient.QueueResults.Enqueue(new FaxQueueResult(false, null, "x"));
        await orchestrator.RunAsync(WriteReport("r1.csv", "5555550200"), MakeSettings());

        var preview = orchestrator.Preview(WriteReport("r2.csv", "5555550300"), MakeSettings().ColumnMap);

        Assert.Equal(1, preview.FailedRetryPlan.NewNumberCount);
        Assert.Equal(0, preview.FailedRetryPlan.SameNumberCount);
        Assert.Single(faxClient.QueuedRequests);
    }
}

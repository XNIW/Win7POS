using System.Globalization;
using Dapper;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Win7POS.Core.Import;
using Win7POS.Core.Tests.Import;
using Win7POS.Data.Import;
using Fixture = Win7POS.Core.Tests.Persistence.HistoricalCloudExportTests.Fixture;

namespace Win7POS.Core.Tests.Persistence;

[TestClass]
public sealed class HistoricalPublicationCorpusTests
{
    [TestMethod]
    public async Task CorrectedReimport_TracksLocalDuplicatesAndUndoIndependentlyPerDevice()
    {
        using var a = await Fixture.CreateAsync(seedLegacy: false);
        using var b = await Fixture.CreateAsync(deviceId: "20000000-0000-4000-8000-000000003020", seedLegacy: false);
        using var original = GetnetTestWorkbook.Legacy(new[] { GetnetTestWorkbook.LegacyRow("SYN-PUB-001", "1200", "20", "1180") });
        using var addition = GetnetTestWorkbook.Legacy(new[] { GetnetTestWorkbook.LegacyRow("SYN-PUB-002", "2200", "20", "2180") });
        using var corrected = GetnetTestWorkbook.Legacy(new[] { GetnetTestWorkbook.LegacyRow("SYN-PUB-001", "1500", "20", "1480") });

        var seed = await ApplyAsync(a, original.Path, 1, 1200);
        await ExportBaselineAsync(a);
        await ExportBaselineAsync(b);
        await ApplyAsync(a, original.Path, 0, 0, duplicates: 1);
        await ApplyAsync(a, addition.Path, 1, 2200);
        await UndoAsync(a, seed);
        var reimport = await ApplyAsync(a, original.Path, 1, 1200);
        await UndoAsync(a, reimport);
        await ApplyAsync(a, corrected.Path, 1, 1500, corrections: 1);
        await ApplyAsync(a, corrected.Path, 0, 0, duplicates: 1);

        var other = await ApplyAsync(b, corrected.Path, 1, 1500);
        AssertLedger(b, 1, 1500, 1480);
        await UndoAsync(b, other);
        AssertLedger(b, 0, 0, 0);
        AssertLedger(a, 2, 3700, 3660);
        using var db = a.Db.Factory.Open();
        Assert.AreEqual(2L, db.ExecuteScalar<long>(
            "SELECT count(*) FROM historical_transactions WHERE supersedes_id IS NOT NULL AND external_id='SYN-PUB-001'"));
    }

    [TestMethod]
    public async Task TwoPageApply_PublishesAll201AcceptedSalesAndUndoReferencesTheirBatch()
    {
        using var f = await Fixture.CreateAsync(seedLegacy: false);
        await ExportBaselineAsync(f);
        using var book = GetnetTestWorkbook.Legacy(Enumerable.Range(1, 201).Select(i =>
            GetnetTestWorkbook.LegacyRow("SYN-PAGE-" + i.ToString("D3", CultureInfo.InvariantCulture), "1500", "20", "1480")));
        var batch = await ApplyAsync(f, book.Path, 201, 301500, pages: 2);
        AssertLedger(f, 201, 301500, 297480);
        await UndoAsync(f, batch);
        AssertLedger(f, 0, 0, 0);
    }

    private static async Task ExportBaselineAsync(Fixture f)
    {
        var state = await f.Service.ReadDatasetAsync(default);
        await new HistoricalCloudExporter(f.Db.Factory).ExportBaselineAsync(f.Archive, f.Backup, await f.Guard(),
            state.RestoreLineageId, default);
    }

    private static async Task<HistoricalSalesOperationReceipt> ApplyAsync(Fixture f, string path, int inserted, long gross,
        int duplicates = 0, int corrections = 0, int pages = 1)
    {
        var analysis = new HistoricalSalesImportAnalyzer().Analyze(new[] { path }, new HistoricalSalesImportOptions { LegacyClpConfirmed = true });
        var state = await f.Service.ReadDatasetAsync(default);
        var merchant = analysis.AcceptedTransactions.First().Merchant;
        var assignments = new[] { new HistoricalMerchantAssignment(merchant, "scope-" + f.BoundDevice, "binding-" + f.BoundDevice, "Synthetic mapping") };
        var op = Guid.NewGuid().ToString("N");
        var plan = new HistoricalSalesImportPlan(op, Fixture.Shop, state.DatasetId, state.DataRevision, 0, analysis,
            assignments, new DateTime(2025, 1, 1), "Synthetic never used before");
        var preview = await f.Service.PreviewAsync(plan, default);
        Assert.AreEqual(corrections, preview.CorrectionCount);
        if (corrections > 0)
            plan = new HistoricalSalesImportPlan(op, Fixture.Shop, state.DatasetId, state.DataRevision, 0, analysis,
                assignments, plan.NativeStartBusinessDateTime, plan.OverlapEvidenceReference,
                preview.Corrections.Select(c => c.Approve("synthetic correction")));

        using var draft = await f.Service.PreparePublicationDraftAsync(plan, f.BoundDevice, default);
        Assert.AreEqual(pages, draft.PageCount);
        if (pages == 2) StringAssert.Contains(draft.ReadPage(2, default).Json, "SYN-PAGE-201");
        var guard = f.ImportGuard(HistoricalImportOperationKind.Apply, op, plan.RequestFingerprint, state.DatasetId);
        var receipt = await f.Service.ApplyAsync(plan, guard, Path.Combine(f.Output, op + ".db"), default, publicationDraft: draft);
        Assert.AreEqual(inserted, receipt.InsertedCount);
        Assert.AreEqual(duplicates, receipt.DuplicateCount);
        Assert.AreEqual(corrections, receipt.CorrectionCount);
        Assert.AreEqual(0, receipt.RejectedCount);
        Assert.AreEqual(gross, receipt.SignedAmountClp);
        Assert.AreEqual(state.DataRevision + inserted, (await f.Service.ReadDatasetAsync(default)).DataRevision);
        using var db = f.Db.Factory.Open();
        Assert.AreEqual(draft.ContentDigest, db.ExecuteScalar<string>(
            "SELECT content_digest FROM historical_publication_outbox WHERE operation_id=@op", new { op }));
        return receipt;
    }

    private static async Task UndoAsync(Fixture f, HistoricalSalesOperationReceipt source)
    {
        var state = await f.Service.ReadDatasetAsync(default);
        var op = Guid.NewGuid().ToString("N");
        using var draft = await f.Service.PrepareUndoPublicationDraftAsync(op, Fixture.Shop, f.BoundDevice, state.DatasetId,
            0, source.BatchId, 1, default);
        Assert.AreEqual(1, draft.PageCount);
        StringAssert.Contains(draft.ReadPage(1, default).Json, source.OperationId);
        var guard = f.ImportGuard(HistoricalImportOperationKind.Undo, op, draft.RequestFingerprint, state.DatasetId);
        var receipt = await f.Service.UndoAsync(source.BatchId, 1, guard, Path.Combine(f.Output, op + ".db"), default, publicationDraft: draft);
        Assert.AreEqual(source.InsertedCount, receipt.InsertedCount);
        Assert.AreEqual(source.SignedAmountClp, receipt.SignedAmountClp);
        Assert.AreEqual(state.DataRevision + source.InsertedCount, (await f.Service.ReadDatasetAsync(default)).DataRevision);
        using var db = f.Db.Factory.Open();
        Assert.AreEqual(source.OperationId, db.ExecuteScalar<string>(
            "SELECT depends_on_operation_id FROM historical_publication_outbox WHERE operation_id=@op", new { op }));
    }

    private static void AssertLedger(Fixture f, long active, long gross, long net)
    {
        using var db = f.Db.Factory.Open();
        Assert.AreEqual(active, db.ExecuteScalar<long>("SELECT count(*) FROM historical_transactions WHERE is_active=1"));
        Assert.AreEqual(gross, db.ExecuteScalar<long>("SELECT COALESCE(SUM(signed_amount_clp),0) FROM historical_transactions WHERE is_active=1"));
        Assert.AreEqual(net, db.ExecuteScalar<long>("SELECT COALESCE(SUM(signed_net_clp),0) FROM historical_transactions WHERE is_active=1"));
        foreach (var table in new[] { "sales", "sales_sync_outbox", "local_stock_movements" })
            Assert.AreEqual(0L, db.ExecuteScalar<long>("SELECT count(*) FROM " + table), table);
    }
}

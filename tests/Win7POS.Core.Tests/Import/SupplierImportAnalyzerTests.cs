using Microsoft.VisualStudio.TestTools.UnitTesting;
using Win7POS.Core.Import;
using Win7POS.Core.Models;

namespace Win7POS.Core.Tests.Import;

[TestClass]
public sealed class SupplierImportAnalyzerTests
{
    [TestMethod]
    [DataRow("Precio", "retailPrice")]
    [DataRow("Precio anterior", "oldRetailPrice")]
    [DataRow("Precio anterior CLP", "oldPurchasePrice")]
    public void SpanishPrice_NoCurrentCostWithoutAnExplicitRole(string header, string role)
    {
        var table = SupplierTable(new[] { "Barcode", "Name", header, "Cantidad" },
            new[] { "000123", "Tazza", "1800", "2" });
        var existing = ExistingCup();
        existing[0].PurchasePrice = 1200;
        var blocked = SupplierImportAnalyzer.Analyze(table, existing);
        Assert.AreEqual("ambiguous", blocked.Columns[2].HeaderSource);
        Assert.AreEqual(0, blocked.EditableRows.Count);
        Assert.AreEqual(0, blocked.UpdatedProducts.Count);
        StringAssert.EndsWith(blocked.Errors.Single().Message, "|3");
        var resolved = SupplierImportAnalyzer.Analyze(table, existing, new Dictionary<int, string> { [2] = role });
        var row = resolved.UpdatedProducts.Single().Updated;
        Assert.AreEqual("1200", row.PurchasePrice);
        Assert.AreEqual(role == AndroidImportKeys.RetailPrice ? "1800" : "2000", row.RetailPrice);
        Assert.AreEqual("6.5", row.Quantity);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void SpanishPrice_PreviousPriceIsNotAnImplicitPurchase(bool includeCost)
    {
        var headers = new List<string> { "Barcode", "Name", "Precio anterior", "Precio venta", "Cantidad" };
        var values = new List<string> { "000123", "Tazza", "1800", "2300", "2" };
        if (includeCost) { headers.Add("Costo"); values.Add("1200"); }
        var table = SupplierTable(headers.ToArray(), values.ToArray());
        var existing = ExistingCup();
        existing[0].PurchasePrice = 1200;
        var blocked = SupplierImportAnalyzer.Analyze(table, existing, new Dictionary<int, string> { [2] = "" });
        Assert.AreEqual(0, blocked.UpdatedProducts.Count);
        StringAssert.StartsWith(blocked.Errors.Single().Message, "supplier_import_ambiguous_role|");
        var resolved = SupplierImportAnalyzer.Analyze(table, existing,
            new Dictionary<int, string> { [2] = SupplierImportAnalyzer.IgnoreColumnOverride });
        var row = resolved.UpdatedProducts.Single().Updated;
        Assert.AreEqual("1200", row.PurchasePrice);
        Assert.AreEqual("2300", row.RetailPrice);
    }

    [TestMethod]
    public void SpanishPrice_ReversedColumnsKeepBilingualCostAndSaleIndependent()
    {
        var table = SupplierTable(new[] { "Barcode", "Name", "Costo / 进价", "Precio venta", "Precio anterior", "Cantidad" },
            new[] { "000123", "Tazza", "1300", "2300", "1800", "2" });
        var existing = ExistingCup();
        existing[0].PurchasePrice = 1200;
        var blocked = SupplierImportAnalyzer.Analyze(table, existing);
        StringAssert.EndsWith(blocked.Errors.Single().Message, "|5");
        Assert.AreEqual(0, blocked.EditableRows.Count);
        var resolved = SupplierImportAnalyzer.Analyze(table, existing,
            new Dictionary<int, string> { [4] = SupplierImportAnalyzer.IgnoreColumnOverride });
        var row = resolved.UpdatedProducts.Single().Updated;
        Assert.AreEqual("1300", row.PurchasePrice);
        Assert.AreEqual("2300", row.RetailPrice);
        Assert.AreEqual("6.5", row.Quantity);
    }

    [TestMethod]
    [DataRow("Cantidad", "6.5")]
    [DataRow("Stock", "2")]
    [DataRow("Cantidad contada", "2")]
    [DataRow("Quantità contata", "2")]
    [DataRow("Counted quantity", "2")]
    [DataRow("实点数量", "2")]
    public void SupplierHeaders_DeliveryAddsAndCountsReplace(string header, string expected)
    {
        var table = SupplierTable(new[] { "Barcode", "Name", header, "Precio de venta" },
            new[] { "000123", "Tazza", "2", "2.300" });
        var result = SupplierImportAnalyzer.Analyze(table, ExistingCup());
        Assert.AreEqual(0, result.Errors.Count);
        Assert.AreEqual("000123", result.EditableRows.Single().Barcode);
        Assert.AreEqual(expected, result.UpdatedProducts.Single().Updated.Quantity, header);
    }

    [TestMethod]
    [DataRow("Cantidad contada", false, "2", "2")]
    [DataRow("Cantidad contada", true, "2", "2")]
    [DataRow("Counted quantity", true, "0", "0")]
    [DataRow("Quantità contata", false, "", "7.5")]
    [DataRow("实点数量", true, "2", "2")]
    [DataRow("Stock", true, "2", "2")]
    [DataRow("Stock", false, "2", "2")]
    public void SupplierHeaders_CountWinsInEitherOrderAndBlankIsNotZero(
        string countHeader, bool countFirst, string count, string expected)
    {
        var table = SupplierTable(
            new[] { "Barcode", "Name", countFirst ? countHeader : "Cantidad", countFirst ? "Cantidad" : countHeader },
            new[] { "000123", "Tazza", countFirst ? count : "3", countFirst ? "3" : count });
        var result = SupplierImportAnalyzer.Analyze(table, ExistingCup());
        Assert.AreEqual(0, result.Errors.Count);
        Assert.AreEqual(expected, result.UpdatedProducts.Single().Updated.Quantity);
        Assert.AreEqual(count.Length == 0, result.EditableRows.Single().IsDeliveryQuantity);
    }

    [TestMethod]
    [DataRow("Precio de venta", "RetailPrice", "retailPrice")]
    [DataRow("Precio de compra", "Costo", "purchasePrice")]
    [DataRow("Cantidad", "Qty", "quantity")]
    public void SupplierHeaders_DuplicateTargetsRequireExplicitMapping(string first, string second, string key)
    {
        var table = SupplierTable(new[] { "Barcode", "Name", first, second },
            new[] { "000123", "Tazza", "2500", "25" });
        var blocked = SupplierImportAnalyzer.Analyze(table, ExistingCup());
        Assert.AreEqual(0, blocked.EditableRows.Count);
        Assert.AreEqual(0, blocked.UpdatedProducts.Count);
        var issue = blocked.Errors.Single().Message;
        StringAssert.Contains(issue, key);
        StringAssert.Contains(issue, "3, 4");
        var resolved = SupplierImportAnalyzer.Analyze(table, ExistingCup(),
            new Dictionary<int, string> { [2] = "", [3] = key });
        Assert.AreEqual(0, resolved.Errors.Count);
        Assert.AreEqual("manual", resolved.Columns[3].HeaderSource);
        Assert.AreEqual("25", key == "retailPrice" ? resolved.EditableRows.Single().RetailPrice :
            key == "purchasePrice" ? resolved.EditableRows.Single().PurchasePrice : resolved.EditableRows.Single().Quantity);
    }

    [TestMethod]
    public void SupplierHeaders_OldOrDiscountedPricesAloneNeverBecomeCost()
    {
        var table = SupplierTable(new[] { "Barcode", "Name", "Precio de venta anterior", "Precio con descuento" },
            new[] { "000123", "Tazza", "2000", "1500" });
        var row = SupplierImportAnalyzer.Analyze(table, ExistingCup()).EditableRows.Single();
        Assert.AreEqual("", row.PurchasePrice);
        Assert.AreEqual("", row.RetailPrice);
        Assert.IsFalse(row.HasPurchasePriceSource);
    }

    [TestMethod]
    public void SupplierHeaders_SharedPriceAliasRequiresAnExplicitChoice()
    {
        var table = SupplierTable(new[] { "Barcode", "Name", "售价", "Cantidad" },
            new[] { "000123", "Tazza", "2300", "2" });
        var blocked = SupplierImportAnalyzer.Analyze(table, ExistingCup());
        Assert.AreEqual(0, blocked.EditableRows.Count);
        StringAssert.Contains(blocked.Errors.Single().Message, "3");
        var resolved = SupplierImportAnalyzer.Analyze(table, ExistingCup(),
            new Dictionary<int, string> { [2] = AndroidImportKeys.RetailPrice });
        Assert.AreEqual("2300", resolved.EditableRows.Single().RetailPrice);
        Assert.AreEqual("", resolved.EditableRows.Single().PurchasePrice);
    }

    [TestMethod]
    [DataRow("", "4.5")]
    [DataRow("0", "0")]
    public void SupplierHeaders_BlankCountPreservesExistingStock(string count, string expected)
    {
        var table = SupplierTable(new[] { "Barcode", "Name", "Precio de venta", "Cantidad contada" },
            new[] { "000123", "Tazza", "2300", count });
        var analysis = SupplierImportAnalyzer.Analyze(table, ExistingCup());
        Assert.AreEqual(0, analysis.Errors.Count);
        Assert.AreEqual(expected, analysis.UpdatedProducts.Single().Updated.Quantity);
    }

    [TestMethod]
    public void SupplierHeaders_CountAndStockAreTwoAbsoluteTargets()
    {
        var table = SupplierTable(new[] { "Barcode", "Name", "Stock", "Cantidad contada" },
            new[] { "000123", "Tazza", "9", "2" });
        var result = SupplierImportAnalyzer.Analyze(table, ExistingCup());
        Assert.AreEqual(0, result.EditableRows.Count);
        StringAssert.Contains(result.Errors.Single().Message, "3, 4");
    }

    [TestMethod]
    public void SupplierHeaders_WholePriceLabelsSurviveCurrencySuffixes()
    {
        var table = SupplierTable(
            new[] { "Barcode", "Name", "Precio de venta (CLP)", "Precio con descuento (CLP)", "Precio de compra (CLP)" },
            new[] { "000123", "Tazza", "2300", "1500", "1200" });
        var result = SupplierImportAnalyzer.Analyze(table, ExistingCup());
        Assert.AreEqual(0, result.Errors.Count);
        Assert.AreEqual("2300", result.EditableRows.Single().RetailPrice);
        Assert.AreEqual("1200", result.EditableRows.Single().PurchasePrice);
    }

    [TestMethod]
    public void SupplierHeaders_WizardOverrideDoesNotCompeteWithGeneratedCost()
    {
        var table = SupplierTable(new[] { "Barcode", "Name", "售价", "Cantidad" },
            new[] { "000123", "Tazza", "1200", "2" });
        var blocked = SupplierImportAnalyzer.Analyze(table, ExistingCup());
        var mapping = blocked.Columns.ToDictionary(c => c.ColumnIndex, c => c.IsEnabled ? c.CanonicalKey : "");
        mapping[2] = AndroidImportKeys.PurchasePrice;
        var result = SupplierImportAnalyzer.Analyze(table, ExistingCup(), mapping);
        Assert.AreEqual(0, result.Errors.Count);
        Assert.AreEqual("1200", result.EditableRows.Single().PurchasePrice);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(" ")]
    [DataRow("unrecognized")]
    public void AmbiguousPrice_EmptyOrInvalidOverrideDoesNotConsentToSkipping(string choice)
    {
        var table = SupplierTable(new[] { "Barcode", "Name", "售价", "Cantidad" },
            new[] { "000123", "Tazza", "2300", "2" });
        var result = SupplierImportAnalyzer.Analyze(table, ExistingCup(),
            new Dictionary<int, string> { [1] = "", [2] = choice });
        Assert.AreEqual("ambiguous", result.Columns[2].HeaderSource);
        Assert.AreEqual(0, result.EditableRows.Count);
        Assert.AreEqual(0, result.UpdatedProducts.Count);
        StringAssert.EndsWith(result.Errors.Single().Message, "|3");
    }

    [TestMethod]
    public void AmbiguousPrice_ExplicitIgnoreKeepsPriceAndDoesNotMutateTheProposal()
    {
        var table = SupplierTable(new[] { "Barcode", "Name", "售价", "Cantidad" },
            new[] { "000123", "Tazza", "2300", "2" });
        var result = SupplierImportAnalyzer.Analyze(table, ExistingCup(),
            new Dictionary<int, string> { [2] = SupplierImportAnalyzer.IgnoreColumnOverride });
        Assert.AreEqual(0, result.Errors.Count);
        Assert.IsTrue(result.Columns[2].IsExplicitlyIgnored);
        Assert.IsFalse(result.EditableRows.Single().HasRetailPriceSource);
        Assert.AreEqual("6.5", result.UpdatedProducts.Single().Updated.Quantity);
        Assert.AreEqual("2000", result.UpdatedProducts.Single().Updated.RetailPrice);
        var fresh = SupplierImportAnalyzer.Analyze(table, ExistingCup());
        Assert.IsFalse(fresh.Columns[2].IsExplicitlyIgnored);
        Assert.AreEqual(0, fresh.EditableRows.Count);
        Assert.AreEqual("ambiguous", fresh.Columns[2].HeaderSource);
    }

    private static ProductDetailsRow[] ExistingCup() =>
        new[] { new ProductDetailsRow { Id = 1, Barcode = "000123", Name = "Tazza", StockQty = 4.5m, UnitPrice = 2000 } };

    [TestMethod]
    public void Analyze_SecondProductNameOnlyNewProduct_UsesSecondNameAsIdentity()
    {
        var table = SupplierTable(
            new[] { "barcode", "secondProductName", "purchasePrice", "retailPrice" },
            new[] { "990000000001", "Second Name Only", "100", "180" });

        var analysis = SupplierImportAnalyzer.Analyze(table, Array.Empty<ProductDetailsRow>());

        Assert.AreEqual(0, analysis.Errors.Count);
        Assert.AreEqual(1, analysis.NewProducts.Count);
        Assert.AreEqual("Second Name Only", analysis.NewProducts[0].ProductName);
    }

    [TestMethod]
    public void Analyze_DuplicateBarcode_KeepsLastOccurrence()
    {
        var table = SupplierTable(
            new[] { "barcode", "productName", "purchasePrice", "retailPrice" },
            new[] { "990000000002", "First", "100", "180" },
            new[] { "990000000002", "Last", "100", "190" });

        var analysis = SupplierImportAnalyzer.Analyze(table, Array.Empty<ProductDetailsRow>());

        Assert.AreEqual(0, analysis.Errors.Count);
        Assert.AreEqual(1, analysis.NewProducts.Count);
        Assert.AreEqual("Last", analysis.NewProducts[0].ProductName);
        CollectionAssert.AreEqual(new[] { 2, 3 }, analysis.Warnings.Single().Rows.ToArray());
    }

    [TestMethod]
    public void BuildSyncPreview_NewProductMissingRetailPrice_BlocksApply()
    {
        var rows = new[]
        {
            new SupplierImportEditableRow
            {
                RowNumber = 10,
                Barcode = "990000000003",
                ItemNumber = "MISSING-RETAIL",
                ProductName = "Missing Retail",
                PurchasePrice = "100",
                RetailPrice = ""
            }
        };

        var preview = SupplierImportAnalyzer.BuildSyncPreview(rows, Array.Empty<ProductDetailsRow>());

        Assert.IsFalse(preview.CanApply);
        Assert.IsTrue(preview.Errors.Any(error => error.Message.Contains("retailPrice", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void BuildRawTable_CancelledToken_DoesNotReturnPartialTable()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var rows = Enumerable.Range(0, 1000)
            .Select(index => (IReadOnlyList<string>)new[]
            {
                (10000000 + index).ToString(),
                "Product " + index,
                "100",
                "180"
            })
            .ToList();

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            SupplierImportAnalyzer.BuildRawTable("cancel", rows, cancellation.Token));
    }

    [TestMethod]
    public void Analyze_CancelledToken_DoesNotReturnPartialAnalysis()
    {
        var table = SupplierTable(
            new[] { "barcode", "productName", "purchasePrice", "retailPrice" },
            new[] { "990000000004", "Cancelled", "100", "180" });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            SupplierImportAnalyzer.Analyze(
                table,
                Array.Empty<ProductDetailsRow>(),
                cancellation.Token));
    }

    private static SupplierExcelRawTable SupplierTable(params string[][] rows)
    {
        return SupplierImportAnalyzer.BuildRawTable(
            "test",
            rows.Select(row => (IReadOnlyList<string>)row.ToList()).ToList());
    }
}

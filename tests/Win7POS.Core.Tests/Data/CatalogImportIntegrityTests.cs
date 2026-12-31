using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Win7POS.Core.Import;
using Win7POS.Core.ImportDb;
using Win7POS.Data;
using Win7POS.Data.Adapters;
using Win7POS.Data.Import;
using Win7POS.Data.ImportDb;

namespace Win7POS.Core.Tests.Data;

[TestClass]
public sealed class CatalogImportIntegrityTests
{
    [TestMethod]
    public void HeadersGroupsQuotesAndConflicts()
    {
        var row = CsvImportParser.Parse("\uFEFFBarcode;Nome;Cod. articolo;Secondo nome;Vendita;Acquisto;Stock;Fornitore;Categoria\r\n00123;\"Tazza; \"\"Blu\"\"\";TA1;杯;1.990;1,200;4,5;F1;Casa").Rows.Single();
        Assert.AreEqual("00123", row.Barcode);
        Assert.AreEqual("Tazza; \"Blu\"", row.Name);
        Assert.AreEqual("杯", row.Name2);
        Assert.AreEqual("TA1", row.ArticleCode);
        Assert.AreEqual(1990L, row.UnitPrice);
        Assert.AreEqual(1200, row.Cost);
        Assert.AreEqual(4.5m, row.Stock);
        Assert.AreEqual("F1", row.SupplierName);
        Assert.AreEqual("Casa", row.CategoryName);
        var quoted = CsvImportParser.Parse("00123;\"Tazza; Blu\";1500;900;2").Rows.Single();
        Assert.AreEqual(1500L, quoted.UnitPrice);
        Assert.AreEqual("Tazza; Blu", quoted.Name);
        var duplicates = CsvImportParser.Parse("abc,Cup,1500\nabc,Cup,1500\nABC,杯,1400\nx;Cup;9");
        Assert.AreEqual(1, ImportAnalyzer.UniqueRows(duplicates).Count);
        Assert.AreEqual(2, ImportAnalyzer.Analyze(duplicates).Duplicates);
        CollectionAssert.AreEquivalent(new[] { 3, 4 }, duplicates.Errors.Select(e => e.LineNumber).ToArray());
        var invalid = CsvImportParser.Parse("a;A;1.99;100\nb;B;100;bad\nc;C;-1;0\nd;D;9223372036854775808;0\ne;E;0;2147483648");
        Assert.AreEqual(5, invalid.Errors.Count);
        Assert.AreEqual(0, invalid.Rows.Count);
    }

    [TestMethod]
    public async Task PartialUpdatesMatchSimulationPreserveIdentityAndRollback()
    {
        using var db = new Fixture();
        var apply = new ProductImportApplyService(db.Factory);
        var source = CsvImportParser.Parse("00123;Tazza;2500").Rows;
        var simulation = await apply.ApplyAsync(source, new ImportApplyOptions { DryRun = true });
        Assert.AreEqual(2000L, db.Value<long>("SELECT unitPrice FROM products"));
        Assert.AreEqual(0L, db.Value<long>("SELECT count(*) FROM product_price_history"));
        var result = await apply.ApplyAsync(source, new ImportApplyOptions());
        Assert.AreEqual(1, result.AppliedUpdated);
        Assert.AreEqual(simulation.AppliedUpdated, result.AppliedUpdated);
        Assert.AreEqual(1, (await apply.ApplyAsync(source, new ImportApplyOptions())).NoChange);
        Assert.AreEqual(1L, db.Value<long>("SELECT count(*) FROM product_price_history WHERE type='retail' AND old_price=2000 AND new_price=2500"));
        Assert.AreEqual(1L, db.Value<long>("SELECT count(*) FROM products JOIN product_meta USING(barcode) WHERE unitPrice=2500 AND remote_product_id='remote-1' AND article_code='TA1' AND name2='Cup' AND purchase_price=1200 AND purchase_old=1100 AND retail_old=1900 AND supplier_id=91 AND category_id=92 AND stock_qty=4.5"));
        foreach (var (csv, options) in new[]
        {
            ("Barcode;Acquisto\n00123;900", new ImportApplyOptions { UpdateCost = true }),
            ("Barcode;Stock\n00123;5.25", new ImportApplyOptions { UpdateStock = true }),
            ("00123;Tazza;2500;0", new ImportApplyOptions { UpdateCost = true }),
            ("00123;Tazza;;;0", new ImportApplyOptions { UpdateStock = true }),
            ("00123;;Tazza;;2500;;;;F2", new ImportApplyOptions { UpdateDetails = true })
        })
        {
            var rows = CsvImportParser.Parse(csv).Rows;
            Assert.AreEqual(1, (await apply.ApplyAsync(rows, options)).AppliedUpdated);
            Assert.AreEqual(1, (await apply.ApplyAsync(rows, options)).NoChange);
        }
        Assert.AreEqual(1L, db.Value<long>("SELECT count(*) FROM product_meta WHERE supplier_name='F2' AND supplier_id<>91 AND category_id=92 AND stock_qty=0 AND purchase_price=0 AND article_code='TA1'"));
        Assert.AreEqual(3L, db.Value<long>("SELECT count(*) FROM product_price_history"));
        db.Execute("CREATE TRIGGER broken BEFORE INSERT ON product_price_history WHEN NEW.source='QA' BEGIN SELECT RAISE(ABORT,'history trigger'); END;");
        var history = new PriceHistoryRow { ProductBarcode = "00123", Timestamp = "2026-01-01", NewPrice = 500, Type = "retail", Source = "QA" };
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => apply.ApplyAsync(
            CsvImportParser.Parse("00123;Tazza;2600").Rows, new ImportApplyOptions(), priceHistoryRows: new[] { history }));
        StringAssert.Contains(ex.Message, "history trigger");
        Assert.AreEqual(2500L, db.Value<long>("SELECT unitPrice FROM products"));
        history.Source = "LOCAL";
        var restored = await apply.ApplyAsync(source, new ImportApplyOptions(), priceHistoryRows: new[] { history, history, new PriceHistoryRow() });
        Assert.AreEqual(1, restored.PriceHistoryInserted);
        Assert.AreEqual(1, restored.PriceHistoryDuplicates);
        Assert.AreEqual(1, restored.PriceHistorySkipped);
    }

    [TestMethod]
    public async Task TransactionChecksFullBaselineOutsideFirstPage()
    {
        using var db = new Fixture();
        var rows = Enumerable.Range(1, 1000).Select(n => new ImportRow { Barcode = "C" + n, UnitPrice = 100, Name = "Cup" }).ToList();
        rows.Add(new ImportRow { Barcode = "00123", Name = "Tazza", UnitPrice = 2500 });
        var options = new ImportApplyOptions();
        ImportDiffResult diff;
        using (var conn = db.Factory.Open())
            diff = await new ImportDiffer(new ProductSnapshotLookupAdapter(conn, null)).DiffAsync(rows, 200, options);
        Assert.AreEqual(200, diff.Items.Count);
        db.Execute("UPDATE products SET unitPrice=2300");
        var service = new ProductImportApplyService(db.Factory);
        await Assert.ThrowsExactlyAsync<ImportPreviewChangedException>(() => service.ApplyAsync(rows, options, expected: diff));
        Assert.AreEqual(2300L, db.Value<long>("SELECT unitPrice FROM products"));
        Assert.AreEqual(1L, db.Value<long>("SELECT count(*) FROM products"));
    }

    [TestMethod]
    public async Task BothWorkbookReadersRoundTripAllSheetsThroughGenericService()
    {
        using var db = new Fixture();
        var file = Path.Combine(db.Root, "catalog.xlsx");
        ProductDbExcelWriter.Write(file, new ProductDbWorkbook
        {
            Products = new[] { new ProductRow { Barcode = "007", Name = "杯", SupplierId = 93, CategoryId = 94, SupplierName = "F3",
                CategoryName = "C4", StockQty = 4.5m, RetailPrice = long.MaxValue, PurchasePrice = 1200, PurchaseOld = 1100, RetailOld = 1900 } },
            Suppliers = new[] { new SupplierRow { Id = 93, Name = "F3" } },
            Categories = new[] { new CategoryRow { Id = 94, Name = "C4" } },
            PriceHistory = new[] { new PriceHistoryRow { ProductBarcode = "007", Timestamp = "2026-01-01T00:00:00.1234567Z", Type = "retail", Source = "QA", OldPrice = 1900, NewPrice = long.MaxValue } }
        });
        foreach (var book in new[] { ProductDbExcelReader.Read(file), ProductDbExcelReader.ReadWithExcelDataReader(file) })
        {
            var p = book.Products.Single();
            Assert.AreEqual(93, p.SupplierId);
            Assert.AreEqual(94, p.CategoryId);
            var outcome = await new ProductImportApplyService(db.Factory).ApplyAsync(new[] { new ImportRow {
                Barcode=p.Barcode, Name=p.Name, UnitPrice=p.RetailPrice, Cost=p.PurchasePrice, RetailOld=p.RetailOld, PurchaseOld=p.PurchaseOld,
                SupplierId=p.SupplierId, CategoryId=p.CategoryId, SupplierName=p.SupplierName, CategoryName=p.CategoryName, Stock=p.StockQty
            } }, new ImportApplyOptions(), book.Suppliers, book.Categories, book.PriceHistory);
            Assert.AreEqual(1, outcome.PriceHistoryInserted + outcome.PriceHistoryDuplicates);
            Assert.AreEqual(long.MaxValue, db.Value<long>("SELECT unitPrice FROM products WHERE barcode='007'"));
            Assert.AreEqual(1L, db.Value<long>("SELECT count(*) FROM product_meta WHERE barcode='007' AND supplier_id=93 AND category_id=94 AND stock_qty=4.5 AND purchase_old=1100 AND retail_old=1900"));
            Assert.AreEqual(1L, db.Value<long>("SELECT count(*) FROM product_price_history WHERE barcode='007' AND type='retail'"));
        }
    }

    [TestMethod]
    public async Task ForeignAndConflictingReferenceIdsRollBack()
    {
        using var db = new Fixture();
        var apply = new ProductImportApplyService(db.Factory);
        var row = new ImportRow { Barcode = "009", Name = "Cup", UnitPrice = 1990, SupplierId = 91, SupplierName = "Other" };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => apply.ApplyAsync(new[] { row }, new ImportApplyOptions()));
        db.Execute("UPDATE suppliers SET remote_supplier_id='R1' WHERE id=91");
        row.SupplierName = "F1";
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => apply.ApplyAsync(new[] { row }, new ImportApplyOptions()));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => apply.ApplyAsync(new[] { row }, new ImportApplyOptions(),
            new[] { new SupplierRow { Id = 93, Name = "A" }, new SupplierRow { Id = 93, Name = "B" } }));
        Assert.AreEqual(1L, db.Value<long>("SELECT count(*) FROM products"));
        Assert.AreEqual(1L, db.Value<long>("SELECT count(*) FROM suppliers"));
    }

    [TestMethod]
    public void NativeExcelPricesAndMissingFieldsUseHeadersOnly()
    {
        using var db = new Fixture();
        var file = Path.Combine(db.Root, "native.xlsx");
        using (var workbook = new ClosedXML.Excel.XLWorkbook())
        {
            var sheet = workbook.AddWorksheet("Products");
            sheet.Cell("A1").Value = "Barcode";
            sheet.Cell("B1").Value = "PurchasePrice";
            sheet.Cell("C1").Value = "Stock";
            sheet.Cell("A2").Value = "00123";
            sheet.Cell("B2").Value = 1990;
            sheet.Cell("B2").Style.NumberFormat.Format = "#,##0";
            sheet.Cell("C2").Value = 4.5;
            workbook.SaveAs(file);
        }
        foreach (var book in new[] { ProductDbExcelReader.Read(file), ProductDbExcelReader.ReadWithExcelDataReader(file) })
        {
            var row = book.Products.Single();
            Assert.AreEqual(1990, row.PurchasePrice);
            Assert.AreEqual(4.5m, row.StockQty);
            Assert.IsFalse(row.HasRetailPrice);
            Assert.IsTrue(string.IsNullOrEmpty(row.Name));
        }
    }

    [TestMethod]
    [DataRow("RetailPrice", false)]
    [DataRow("RetailPrice", true)]
    [DataRow("Precio venta", false)]
    [DataRow("Precio venta", true)]
    public void AmbiguousPriceColumnsFailBeforeMapping(string second, bool legacy)
    {
        using var db = new Fixture();
        var file = Path.Combine(db.Root, "duplicate.xlsx");
        using (var workbook = new ClosedXML.Excel.XLWorkbook())
        {
            var sheet = workbook.AddWorksheet("Productos");
            sheet.Cell("A1").Value = "Barcode";
            sheet.Cell("B1").Value = "Name";
            sheet.Cell("C1").Value = "RetailPrice";
            sheet.Cell("D1").Value = second;
            sheet.Cell("A2").Value = "00123";
            sheet.Cell("B2").Value = "Tazza";
            sheet.Cell("C2").Value = 2500;
            sheet.Cell("D2").Value = 25;
            workbook.SaveAs(file);
        }
        var error = Assert.ThrowsExactly<FormatException>(() =>
        {
            if (legacy) ProductDbExcelReader.ReadWithExcelDataReader(file);
            else ProductDbExcelReader.Read(file);
        });
        foreach (var token in new[] { "Productos", "C", "D", "RetailPrice", second })
            StringAssert.Contains(error.Message, token);
        Assert.AreEqual(2000L, db.Value<long>("SELECT unitPrice FROM products"));
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task DedicatedSheetsCannotRestoreInactiveReferences(bool insert, bool byId)
    {
        using var db = new Fixture();
        var apply = new ProductImportApplyService(db.Factory);
        var suppliers = new[] { new SupplierRow { Id = 91, Name = "F1" }, new SupplierRow { Id = 99, Name = "F2" } };
        var categories = new[] { new CategoryRow { Id = 92, Name = "Casa" } };
        var row = new ImportRow { Barcode = insert ? "009" : "00123", Name = "Cup", UnitPrice = 2500,
            SupplierId = byId ? 91 : null, SupplierName = "F1", CategoryId = byId ? 92 : null, CategoryName = "Casa", ArticleCode = "EDIT" };
        var options = new ImportApplyOptions { DryRun = true, UpdateDetails = true };
        Task Apply() => apply.ApplyAsync(new[] { row }, options, suppliers, categories);
        await Apply();
        Assert.AreEqual(1L, db.Value<long>("SELECT count(*) FROM suppliers"));
        foreach (var table in new[] { "suppliers", "categories" })
        {
            db.Execute("UPDATE " + table + " SET is_active=0");
            foreach (var dry in new[] { false, true })
            {
                options.DryRun = dry;
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(Apply);
                Assert.AreEqual(0L, db.Value<long>("SELECT is_active FROM " + table));
                Assert.AreEqual(1L, db.Value<long>("SELECT count(*) FROM suppliers"));
                Assert.AreEqual(1L, db.Value<long>("SELECT count(*) FROM products"));
                Assert.AreEqual(2000L, db.Value<long>("SELECT unitPrice FROM products"));
            }
            db.Execute("UPDATE " + table + " SET is_active=1");
        }
        db.Execute("UPDATE suppliers SET is_active=0; UPDATE categories SET is_active=0");
        await apply.ApplyAsync(new[] { new ImportRow { Barcode = "010", Name = "Other", UnitPrice = 25 } },
            new ImportApplyOptions(), suppliers, categories);
        Assert.AreEqual(2L, db.Value<long>("SELECT count(*) FROM products"));
        Assert.AreEqual(0L, db.Value<long>("SELECT is_active FROM suppliers WHERE id=91"));
        Assert.AreEqual(0L, db.Value<long>("SELECT is_active FROM categories WHERE id=92"));
    }

    [TestMethod]
    [DataRow("quantity", "2", "6.5")]
    [DataRow("quantity", "4.5", "9")]
    [DataRow("quantity", "0", "4.5")]
    [DataRow("quantity", "999999999", null)]
    [DataRow("Stock", "2", "2")]
    [DataRow("Existencias", "2", "2")]
    [DataRow("realQuantity", "2", "2")]
    public async Task SupplierWorkbookSeparatesDeliveryFromCount(string field, string input, string? expected)
    {
        using var db = new Fixture();
        var table = SupplierImportAnalyzer.BuildRawTable("load", new IReadOnlyList<string>[]
        {
            new[] { "barcode", "productName", "purchasePrice", "retailPrice", field },
            new[] { "00123", "Tazza", "1200", "2000", input }
        });
        var rows = SupplierImportAnalyzer.Analyze(table, Array.Empty<Win7POS.Core.Models.ProductDetailsRow>()).EditableRows.ToArray();
        var service = new SupplierExcelImportApplier(db.Factory);
        var preview = await service.BuildPreviewAsync(rows);
        if (expected == null)
            Assert.IsFalse(preview.CanApply);
        else
        {
            Assert.IsTrue(preview.CanApply);
            var result = await service.ApplyAsync(preview, new SupplierExcelImportApplyOptions { DryRun = true });
            Assert.AreEqual(0, result.Errors);
            Assert.AreEqual(4.5m, db.Value<decimal>("SELECT stock_qty FROM product_meta"));
            await service.ApplyAsync(preview, new SupplierExcelImportApplyOptions());
        }
        Assert.AreEqual(decimal.Parse(expected ?? "4.5", System.Globalization.CultureInfo.InvariantCulture),
            db.Value<decimal>("SELECT stock_qty FROM product_meta"));
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "Win7POS.Catalog." + Guid.NewGuid().ToString("N"));
        internal readonly SqliteConnectionFactory Factory;
        private readonly IDisposable _owned;

        internal Fixture()
        {
            Directory.CreateDirectory(Root);
            var options = PosDbOptions.ForPath(Path.Combine(Root, "pos.db"));
            _owned = OwnedSqliteTestFile.Create(options.DbPath);
            DbInitializer.EnsureCreated(options);
            Factory = new SqliteConnectionFactory(options);
            Execute(@"INSERT INTO suppliers(id,name) VALUES(91,'F1'); INSERT INTO categories(id,name) VALUES(92,'Casa');
INSERT INTO products(barcode,name,unitPrice,remote_product_id) VALUES('00123','Tazza',2000,'remote-1');
INSERT INTO product_meta(barcode,article_code,name2,purchase_price,purchase_old,retail_old,stock_qty,supplier_id,supplier_name,category_id,category_name)
VALUES('00123','TA1','Cup',1200,1100,1900,4.5,91,'F1',92,'Casa');");
        }

        internal void Execute(string sql) { using var conn = Factory.Open(); conn.Execute(sql); }
        internal T Value<T>(string sql) { using var conn = Factory.Open(); return conn.QuerySingle<T>(sql); }
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            _owned.Dispose();
            Directory.Delete(Root, true);
        }
    }
}

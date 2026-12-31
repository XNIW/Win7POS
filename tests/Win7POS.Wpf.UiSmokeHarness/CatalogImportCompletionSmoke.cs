using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Win7POS.Core.Import;
using Win7POS.Data;
using Win7POS.Wpf.Import;
using Win7POS.Wpf.Products;

namespace Win7POS.Wpf.UiSmokeHarness
{
    internal static class CatalogImportCompletionSmoke
    {
        private static void Require(bool ok, string detail) => FunctionalCompletionSmoke.Require(ok, detail);

        internal static async Task RunAsync()
        {
            var options = PosDbOptions.Default();
            var folder = Path.Combine(Path.GetDirectoryName(options.DbPath), "catalog-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "catalog.csv");
            var service = new ImportWorkflowService();
            var source = new SqliteConnectionFactory(options);
            using (var conn = source.Open())
            {
                conn.Execute(@"INSERT INTO products(barcode,name,unitPrice) VALUES('QA-00123','Tazza; ""Blu""',2000);
INSERT INTO product_meta(barcode,article_code,name2,purchase_price,stock_qty,supplier_name,category_name)
VALUES('QA-00123','TA1','杯',1200,4.5,'F1','Casa')");
            }
            using (var conn = source.Open())
            {
                conn.Execute(@"INSERT INTO suppliers(id,name) VALUES(9001,'F1');
INSERT INTO categories(id,name) VALUES(9002,'Casa');
UPDATE product_meta SET supplier_id=9001,category_id=9002,purchase_old=1100,retail_old=1900 WHERE barcode='QA-00123';
INSERT INTO product_price_history(barcode,timestamp,type,old_price,new_price,source)
VALUES('QA-00123','2026-01-01 11:00:00','retail',1900,2000,'QA');");
            }
            var exporter = new ProductsWorkflowService();
            var workbook = Path.Combine(folder, "catalog.xlsx");
            await exporter.ExportWorkbookAsync(workbook);
            var restored = PosDbOptions.ForPath(Path.Combine(folder, "restored.db"));
            using var workbookAuthority = PosDatabaseAuthorityLease.AcquireSyntheticNew(restored);
            var xlsx = await service.AnalyzeAsync(workbook, restored.DbPath);
            await service.ApplyAsync(xlsx.RowsModel, xlsx.DiffModel, true, true, false, false, restored.DbPath);
            using (var conn = new SqliteConnectionFactory(restored).Open())
                Require(conn.QuerySingle<int>(@"SELECT count(*) FROM products JOIN product_meta USING(barcode)
JOIN product_price_history USING(barcode) JOIN suppliers ON suppliers.id=product_meta.supplier_id
JOIN categories ON categories.id=product_meta.category_id
WHERE barcode='QA-00123' AND suppliers.id=9001 AND suppliers.name='F1' AND categories.id=9002 AND categories.name='Casa'
AND purchase_old=1100 AND retail_old=1900 AND stock_qty=4.5 AND type='retail' AND new_price=2000 AND old_price=1900 AND source='QA'") == 1,
                    "workbook round trip lost IDs, metadata or history");
            await exporter.ExportSingleCsvAsync(file);
            var exported = File.ReadAllLines(file);
            var record = exported.Single(x => x.StartsWith("QA-00123;", StringComparison.Ordinal));
            File.WriteAllLines(file, new[] { exported[0], record });
            var db = PosDbOptions.ForPath(Path.Combine(folder, "empty.db"));
            using var authority = PosDatabaseAuthorityLease.AcquireSyntheticNew(db);
            var factory = new SqliteConnectionFactory(db);
            long Value(string sql)
            {
                using var conn = factory.Open();
                return conn.QuerySingle<long>(sql);
            }

            Task<ImportApplyUiResult> Apply(ImportAnalyzeUiResult model, bool simulate = false) =>
                service.ApplyAsync(model.RowsModel, model.DiffModel, true, true, false, simulate, db.DbPath);

            var preview = await service.AnalyzeAsync(file, db.DbPath);
            Require(preview.NewCount == 1 && preview.ErrorCount == 0, "export round trip");
            var dry = await Apply(preview, true);
            Require(dry.Applied.AppliedInserted == 1 && Value("SELECT count(*) FROM products") == 0, "simulation mutated catalog");
            var applied = await Apply(preview);
            Require(applied.Applied.AppliedInserted == dry.Applied.AppliedInserted &&
                Value(@"SELECT count(*) FROM products JOIN product_meta USING(barcode)
WHERE barcode='QA-00123' AND name='Tazza; ""Blu""' AND article_code='TA1' AND name2='杯' AND stock_qty=4.5
AND unitPrice=2000 AND purchase_price=1200 AND supplier_id IS NOT NULL AND category_id IS NOT NULL") == 1, "export fields lost");
            preview = await service.AnalyzeAsync(file, db.DbPath);
            Require(preview.UnchangedCount == 1 && (await Apply(preview)).Applied.NoChange == 1, "non-idempotent export");

            File.WriteAllText(file, "QA-00123;Tazza;2500");
            preview = await service.AnalyzeAsync(file, db.DbPath);
            var stamp = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, "QA-00123;Tazza;2100");
            File.SetLastWriteTimeUtc(file, stamp);
            var blocked = false;
            try { await Apply(preview); } catch (InvalidOperationException) { blocked = true; }
            Require(blocked && Value("SELECT unitPrice FROM products") == 2000, "same-size replacement accepted");

            preview = await service.AnalyzeAsync(file, db.DbPath);
            var realBackup = service.BackupAsync;
            service.BackupAsync = (_, __) => throw new IOException("synthetic backup error");
            blocked = false;
            try { await Apply(preview); } catch (InvalidOperationException ex) { blocked = ex.InnerException is IOException; }
            finally { service.BackupAsync = realBackup; }
            Require(blocked && Value("SELECT unitPrice FROM products") == 2000, "failed backup allowed a write");
            using (var conn = factory.Open()) conn.Execute("UPDATE products SET unitPrice=2300");
            blocked = false;
            try { await Apply(preview); } catch (InvalidOperationException) { blocked = true; }
            Require(blocked && Value("SELECT unitPrice FROM products") == 2300, "same-kind conflict lost");
            Require(Value("SELECT count(*) FROM catalog_import_outbox") + Value("SELECT count(*) FROM article_mutation_outbox") == 0,
                "generic import enqueued server work");

            var vm = new ImportViewModel { SelectedPath = file };
            vm.AnalyzeCommand.Execute(null);
            var second = Path.Combine(folder, "b.csv");
            File.WriteAllLines(second, Enumerable.Range(1, 202).Select(n => "B" + n + ";Cup;" + (n == 202 ? "err" : "10")));
            vm.SelectedPath = second;
            await CartPerformanceRegressionSmoke.WaitAsync(() => !vm.IsBusy, "cancel file A", 15000);
            Require(!vm.CanApplyImport && vm.DiffItems.Count == 0, "file A published for file B");
            vm.AnalyzeCommand.Execute(null);
            vm.UpdatePrice = false;
            await CartPerformanceRegressionSmoke.WaitAsync(() => !vm.IsBusy, "cancel options", 15000);
            Require(!vm.CanApplyImport, "old options applied");
            vm.AnalyzeCommand.Execute(null);
            await CartPerformanceRegressionSmoke.WaitAsync(() => !vm.IsBusy, "file B", 15000);
            Require(!vm.CanApplyImport && vm.DiffItems.Count == 200 && ((ImportDiffItem)vm.DiffItems[0]).LineNumber == 202,
                "late invalid price unavailable");
            vm.NextPageCommand.Execute(null);
            Require(vm.DiffItems.Count == 2, "second preview page missing");
            await CheckSupplierMappingAsync(folder);
        }

        private static async Task CheckSupplierMappingAsync(string folder)
        {
            var file = Path.Combine(folder, "supplier.xlsx");
            SupplierExcelWpfViewModelSmoke.CreateSupplierFixture(file, "xlsx", "Mapping");
            var wizard = new SupplierExcelImportViewModel { SelectedPath = file };
            Task Idle() => CartPerformanceRegressionSmoke.WaitAsync(() => !wizard.IsBusy, "wizard idle", 15000);
            wizard.AnalyzeCommand.Execute(null);
            await Idle();
            Require(wizard.StepIndex == 1 && wizard.CanProceedToStep3, "missing mapping");
            var analysis = wizard.Analysis;
            wizard.NextCommand.Execute(null);
            await Idle();
            Require(wizard.StepIndex == 2 && ReferenceEquals(analysis, wizard.Analysis), "unchanged mapping reanalyzed");
            var row = wizard.EditableRows.Single();
            row.PurchasePrice = "1.990";
            row.RetailPrice = "";
            wizard.MarkupPercent = "50";
            wizard.RoundTo = 1;
            var grid = 0;
            var totals = 0;
            wizard.EditableRows.CollectionChanged += (_, __) => grid++;
            wizard.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(wizard.MissingNewRetailPriceCount)) totals++; };
            wizard.ApplyMarkupCommand.Execute(null);
            Require(grid == 0 && totals == 1 && row.RetailPrice == "2985" && wizard.MissingNewRetailPriceCount == 0,
                "bulk markup rebuilt rows or repeated totals");
            wizard.BackCommand.Execute(null);
            var column = wizard.Columns.First(x => x.CanonicalKey == AndroidImportKeys.PurchasePrice);
            column.IsEnabled = false;
            wizard.NextCommand.Execute(null);
            Require(wizard.IsBusy, "changed mapping did not reanalyze");
            wizard.CancelCommand.Execute(null);
            await Idle();
            Require(wizard.StepIndex == 1 && !wizard.CanApply && wizard.SyncPreview == null, "cancelled mapping advanced");
            column.IsEnabled = true;
            wizard.NextCommand.Execute(null);
            await Idle();
            Require(wizard.StepIndex == 2 && !ReferenceEquals(analysis, wizard.Analysis), "mapping not recomputed");
            File.AppendAllText(file, "source changed");
            wizard.SyncPreviewCommand.Execute(null);
            await Idle();
            Require(wizard.StepIndex == 2 && !wizard.CanApply && wizard.SyncPreview == null, "replaced supplier file accepted");
        }
    }
}

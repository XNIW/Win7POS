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
            await new ProductsWorkflowService().ExportSingleCsvAsync(file);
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
        }
    }
}

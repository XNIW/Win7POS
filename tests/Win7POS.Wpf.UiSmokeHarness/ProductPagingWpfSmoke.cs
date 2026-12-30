using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Dapper;
using Microsoft.Data.Sqlite;
using Win7POS.Data;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Infrastructure;
using Win7POS.Wpf.Localization;
using Win7POS.Wpf.Products;

namespace Win7POS.Wpf.UiSmokeHarness
{
    internal static class ProductPagingWpfSmoke
    {
        private const int RowCount = 100000;

        internal static async Task<string> RunAsync()
        {
            TypedQaDiagnosticWriter.BeginScenario(null, "product-paging-dispatcher");
            try { return await RunCoreAsync().ConfigureAwait(true); }
            catch (Exception error) { TypedQaDiagnosticWriter.CompleteScenario(false, error); throw; }
        }

        private static async Task<string> RunCoreAsync()
        {
            var options = PosDbOptions.Default();
            DbInitializer.EnsureCreated(options);
            var factory = new SqliteConnectionFactory(options);
            Seed(factory);

            var dispatcherThread = Thread.CurrentThread.ManagedThreadId;
            var service = ProductsWorkflowService.CreateDefault();
            var pageTask = service.LoadDetailsPageAsync(
                string.Empty,
                targetPage: 1,
                pageSize: 200);
            var probeCount = 0;
            var wrongThreadProbe = false;
            var pagingWasInFlightDuringProbe = false;
            var dispatcherProbe = Dispatcher.CurrentDispatcher.InvokeAsync(
                () =>
                {
                    probeCount++;
                    wrongThreadProbe |= Thread.CurrentThread.ManagedThreadId != dispatcherThread;
                    pagingWasInFlightDuringProbe |= !pageTask.IsCompleted;
                },
                DispatcherPriority.Send);

            var page = await pageTask.ConfigureAwait(true);
            await dispatcherProbe.Task.ConfigureAwait(true);
            TypedQaDiagnosticWriter.RecordAssertion(page.Items.Count == 200, 200, page.Items.Count);
            TypedQaDiagnosticWriter.RecordAssertion(page.TotalCount == RowCount, RowCount, page.TotalCount);
            TypedQaDiagnosticWriter.RecordAssertion(probeCount == 1, 1, probeCount);
            TypedQaDiagnosticWriter.RecordAssertion(!wrongThreadProbe, false, wrongThreadProbe);
            await VerifyViewModelAsync(dispatcherThread);
            await VerifyStockAsync(factory);
            TypedQaDiagnosticWriter.CompleteScenario(page.Items.Count == 200 && page.TotalCount == RowCount && probeCount == 1 && !wrongThreadProbe);

            if (page.Items.Count != 200 || page.TotalCount != RowCount)
                return "FAIL product paging result mismatch.";
            if (probeCount != 1)
                return "FAIL WPF dispatcher probe did not execute exactly once.";
            if (wrongThreadProbe)
                return "FAIL dispatcher probe ran on an unexpected thread.";

            return "PASS product paging dispatcher remained responsive; " +
                   "rows=" + RowCount.ToString() +
                   " probes=" + probeCount.ToString() +
                   " paging_in_flight_during_probe=" + pagingWasInFlightDuringProbe.ToString() +
                   " load_refresh_probes=PASS stats_lifetime=PASS stock_cultures=it,es,en,zh-CN.";
        }

        private static void Require(bool condition, string message)
        {
            TypedQaDiagnosticWriter.RecordAssertion(condition);
            if (!condition) throw new InvalidOperationException(message);
        }

        private static bool Unavailable(ProductsViewModel vm) =>
            vm.CatalogStatsChips.Count == 4 &&
            vm.CatalogStatsChips.All(chip => chip.Value == PosLocalization.T("common.unavailableShort"));

        private static async Task VerifyViewModelAsync(int dispatcherThread)
        {
            using var gate = new SemaphoreSlim(0, 1);
            var dispatcher = Dispatcher.CurrentDispatcher;
            var calls = 0;
            TaskCompletionSource<CancellationToken> started = null;
            TaskCompletionSource<ProductCatalogStats> result = null;
            var service = new ProductsWorkflowService(gate, token =>
            {
                Interlocked.Increment(ref calls);
                var pending = result.Task;
                started.SetResult(token);
                return pending;
            });
            var current = true;
            using var vm = new ProductsViewModel(null, service, () => current);

            async Task<CancellationToken> StartAsync(bool refresh)
            {
                started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
                result = new TaskCompletionSource<ProductCatalogStats>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (refresh) vm.RefreshCommand.Execute(null);
                var load = vm.LoadAsync();
                Require(ReferenceEquals(load, vm.LoadAsync()), "Overlapping loads were not coalesced.");
                // The page cannot complete until the UI processes this probe. No timing assumption on SQLite.
                await dispatcher.InvokeAsync(() =>
                {
                    Require(Thread.CurrentThread.ManagedThreadId == dispatcherThread && !load.IsCompleted &&
                            vm.IsBusy && !vm.RefreshCommand.CanExecute(null), "Load/refresh dispatcher was not responsive.");
                    gate.Release();
                }, DispatcherPriority.Send);
                await load;
                var token = await started.Task;
                Require(!vm.IsBusy && vm.Items.Count == 200 && vm.TotalCount == RowCount &&
                    vm.NextPageCommand.CanExecute(null) && vm.RefreshCommand.CanExecute(null) &&
                    !vm.CatalogStatsTask.IsCompleted && Unavailable(vm), "Statistics delayed the usable page.");
                await gate.WaitAsync();
                return token;
            }

            var firstToken = await StartAsync(false);
            var first = result;
            var firstTask = vm.CatalogStatsTask;
            vm.SelectedProduct = vm.Items[5];
            var selectedId = vm.SelectedProduct.Id;
            await StartAsync(true);
            Require(firstToken.IsCancellationRequested && vm.SelectedProduct?.Id == selectedId, "Refresh lost selection or old request.");
            result.SetResult(new ProductCatalogStats { TotalProducts = RowCount, TotalStockUnits = 12 });
            await vm.CatalogStatsTask;
            first.SetResult(new ProductCatalogStats { TotalStockUnits = 99 });
            await firstTask;
            await vm.LoadAsync();
            Require(calls == 2 && vm.CatalogStatsChips[3].Value == "12", "Late stats overwrote refresh or re-entry queried twice.");

            await StartAsync(true);
            result.SetException(new InvalidOperationException("Synthetic statistics fault"));
            await vm.CatalogStatsTask;
            Require(Unavailable(vm) && vm.NextPageCommand.CanExecute(null), "Statistics failure blocked paging or showed zero.");

            var failed = vm.CatalogStatsTask;
            var revision = CatalogEvents.Revision;
            started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            result = new TaskCompletionSource<ProductCatalogStats>(TaskCreationOptions.RunContinuationsAsynchronously);
            Require(calls == 3 && vm.LoadAsync().IsCompleted && !ReferenceEquals(vm.CatalogStatsTask, failed),
                "Reopening an unchanged catalog did not retry failed statistics independently of the page.");
            await started.Task;
            var retry = vm.CatalogStatsTask;
            Require(vm.LoadAsync().IsCompleted && ReferenceEquals(retry, vm.CatalogStatsTask) &&
                !vm.IsBusy && vm.NextPageCommand.CanExecute(null) && Unavailable(vm), "Statistics retry blocked paging or overlapped.");
            result.SetResult(new ProductCatalogStats { TotalProducts = 123, TotalCategories = 3, TotalSuppliers = 4, TotalStockUnits = 12 });
            await retry;
            await vm.LoadAsync();
            Require(calls == 4 && ReferenceEquals(retry, vm.CatalogStatsTask) && CatalogEvents.Revision == revision &&
                vm.CatalogStatsChips.Select(x => x.Value).SequenceEqual(new[] { "123", "3", "4", "12" }),
                "Re-entry did not recover all four statistics exactly once.");

            await StartAsync(true);
            CatalogEvents.AdvanceRevision();
            result.SetResult(new ProductCatalogStats { TotalStockUnits = 77 });
            await vm.CatalogStatsTask;
            Require(Unavailable(vm), "Invalidated catalog revision was published.");
            await StartAsync(false);
            current = false;
            result.SetResult(new ProductCatalogStats { TotalStockUnits = 66 });
            await vm.CatalogStatsTask;
            Require(Unavailable(vm), "A different operator or shop received stale statistics.");
            current = true;
            var lastToken = await StartAsync(true);
            var drain = vm.StopAsync();
            Require(!drain.IsCompleted, "Session closed before outstanding reads drained.");
            result.SetResult(new ProductCatalogStats { TotalStockUnits = 88 });
            await drain;
            Require(lastToken.IsCancellationRequested && Unavailable(vm), "Detached session received late statistics.");
        }

        private static async Task VerifyStockAsync(SqliteConnectionFactory factory)
        {
            using (var connection = factory.Open())
                connection.Execute(@"
UPDATE products SET is_active=0 WHERE id>2;
UPDATE product_meta SET stock_qty=1.25 WHERE barcode='WPF-00000001';
UPDATE product_meta SET stock_qty=2.125 WHERE barcode='WPF-00000002';");
            var original = PosLocalization.Current.CurrentLanguage;
            try
            {
                PosLocalization.Current.SetLanguage("it");
                using var vm = new ProductsViewModel();
                using (var metrics = SqliteWorkMetrics.Begin())
                {
                    await vm.LoadAsync();
                    await vm.CatalogStatsTask;
                    Require(metrics.ProductCommandsOnCallingThread == 0, "Catalog query ran on the dispatcher.");
                }
                Require(vm.TotalCount == 2 && vm.CatalogStatsChips[3].Value == "3,375", "Italian stock total was rounded.");
                vm.SearchText = "WPF-00000001";
                var filtered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(vm.IsBusy) && !vm.IsBusy) filtered.TrySetResult(true);
                };
                vm.ApplyFiltersCommand.Execute(null);
                await filtered.Task;
                Require(vm.Items.Count == 1 && vm.TotalCount == 1 && vm.CatalogStatsChips[0].Value == "2" &&
                    vm.CatalogStatsChips[3].Value == "3,375", "Filter changed global totals.");

                using (var connection = factory.Open())
                    connection.Execute(@"
UPDATE product_meta SET stock_qty=2147483647 WHERE barcode='WPF-00000001';
UPDATE product_meta SET stock_qty=1.2345 WHERE barcode='WPF-00000002';");
                foreach (var language in new[] { "it", "es", "en", "zh-CN" })
                {
                    PosLocalization.Current.SetLanguage(language);
                    using var localized = new ProductsViewModel();
                    await localized.LoadAsync();
                    await localized.CatalogStatsTask;
                    Require(localized.Items.Count == 2 && localized.Items[1].StockQty == 1.2345m &&
                        localized.CatalogStatsChips[3].Value == 2147483648.2345m.ToString("N4", CultureInfo.CurrentCulture) &&
                        localized.CatalogStatsChips[1].Value == "0", "Mixed INTEGER/REAL stock or culture mismatch: " + language);
                }
            }
            finally { PosLocalization.Current.SetLanguage(original); }
        }

        private static void Seed(SqliteConnectionFactory factory)
        {
            using (var connection = factory.Open())
            using (var transaction = connection.BeginTransaction())
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = @"
INSERT INTO products(id, barcode, name, unitPrice, is_active)
VALUES($id, $barcode, $name, $unit_price, 1);
INSERT INTO product_meta(barcode, stock_qty)
VALUES($barcode, 1);";
                var id = command.Parameters.Add("$id", SqliteType.Integer);
                var barcode = command.Parameters.Add("$barcode", SqliteType.Text);
                var name = command.Parameters.Add("$name", SqliteType.Text);
                var unitPrice = command.Parameters.Add("$unit_price", SqliteType.Integer);
                command.Prepare();

                for (var index = 1; index <= RowCount; index++)
                {
                    id.Value = index;
                    barcode.Value = "WPF-" + index.ToString("D8");
                    name.Value = "WPF Product " + index.ToString("D8");
                    unitPrice.Value = 100 + index;
                    command.ExecuteNonQuery();
                }

                transaction.Commit();
            }
        }
    }
}

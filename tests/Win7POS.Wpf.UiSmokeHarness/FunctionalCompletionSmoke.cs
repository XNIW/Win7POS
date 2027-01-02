using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System.Windows.Threading;
using Dapper;
using Win7POS.Core.Pos;
using Win7POS.Data;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Pos;
using Win7POS.Wpf.Pos.Dialogs;
using Win7POS.Wpf.Products;
using Win7POS.Wpf.Infrastructure;
using Win7POS.Wpf.Localization;

namespace Win7POS.Wpf.UiSmokeHarness
{
    internal static class FunctionalCompletionSmoke
    {
        private static string _scenario;
        internal static async Task<string> RunAsync(string dataDir, bool performance, string productCount, string scenario)
        {
            RecoveryStartupTimeline.Record("functional_body_entered");
            _scenario = scenario;
            var options = PosDbOptions.Default();
            // Isolated recovery owns its fully initialized, verified private fixture databases.
            // Other scenarios (including the aggregate run) still require the default database.
            if (!performance && string.Equals(scenario, "IMPORT_RECOVERY_completion", StringComparison.Ordinal))
            {
                Console.WriteLine("FUNCTIONAL_DB_SETUP=default_omitted; reason=isolated_recovery_private_schema");
                using (var process = Process.GetCurrentProcess())
                    File.WriteAllLines(Path.Combine(dataDir, "recovery-entry.txt"), new[] {
                        "entry=canonical; process_creation_to_startup_wall_ms=" + (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds,
                        "marker=FunctionalCompletionSmoke.RunAsync_body_after_PosDbOptions_Default; startup_label_is_legacy_not_Application_Startup",
                        "assemblies=" + string.Join(",", AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name).OrderBy(n => n)) });
            }
            else
                DbInitializer.EnsureCreated(options);
            if (performance) return await CartPerformanceSmoke.RunAsync(dataDir, int.TryParse(productCount, out var count) ? count : 20000);
            var results = new List<string>();
            await CheckAsync(results, "IMPORT_completion", SupplierImportCompletionSmoke.RunAsync);
            await CheckAsync(results, "IMPORT_RECOVERY_completion", CatalogImportRecoveryCompletionSmoke.RunAsync);
            await CheckAsync(results, "PRICE_HISTORY_completion", () => ProductPriceHistoryCompletionSmoke.RunAsync(new List<string>()));
            await CheckAsync(results, "REFUND_completion", RefundCompletionSmoke.RunAsync);
            await CheckAsync(results, "REVERSAL_authorization", ReversalAuthorizationCompletionSmoke.RunAsync);
            await CheckAsync(results, "PERF_visual_lifetime_and_public_commands", CartPerformanceRegressionSmoke.RunAsync);
            await CheckAsync(results, "INTEGRATED_login_sale_retry_receipt_restart", FunctionalSaleSmoke.RunAsync);
            await CheckAsync(results, "LOAD_sync_backup_x86", SyncBackupLoadSmoke.RunAsync);
            await CheckAsync(results, "F06_reversed_preview_delete_close", HeldCartsViewModelSmoke.RunAsync);
            await CheckAsync(results, "F01_export_gate", async () =>
            {
                // A timed-out service is discarded; the harness process exits after this run.
                var service = new PosWorkflowService();
                var export = service.ExportDailyCsvAsync(new DateTime(2026, 9, 25));
                Require(await Task.WhenAny(export, Task.Delay(2000)) == export, "export deadlocked");
                Require(File.Exists(await export), "missing CSV");
                var exportPath = await export;
                File.Delete(exportPath);
                Directory.CreateDirectory(exportPath);
                var writeFailed = false;
                try { await service.ExportDailyCsvAsync(new DateTime(2026, 9, 25)); }
                catch (UnauthorizedAccessException) { writeFailed = true; }
                catch (IOException) { writeFailed = true; }
                finally { Directory.Delete(exportPath); }
                Require(writeFailed, "export file failure was not exercised");
                var next = service.GetSnapshotAsync();
                Require(await Task.WhenAny(next, Task.Delay(2000)) == next, "gate not released");
                await next;
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    var denied = false;
                    try { await service.ExportDailyCsvAsync(DateTime.Today, cancelled.Token); }
                    catch (OperationCanceledException) { denied = true; }
                    Require(denied, "export ignored cancellation");
                    await service.GetSnapshotAsync();
                }
                await Task.WhenAll(service.ExportDailyCsvAsync(DateTime.Today), service.ExportDailyCsvAsync(DateTime.Today), service.GetPrinterSettingsAsync());
            });
            await CheckAsync(results, "HARDWARE_settings_scanner", HardwareSettingsSmoke.RunAsync);
            await CheckAsync(results, "CUSTOMERDISPLAY_polish", CustomerDisplayPolishSmoke.RunAsync);
            await CheckAsync(results, "CUSTOMERDISPLAY_completion", CustomerDisplayCompletionSmoke.RunAsync);
            await CheckAsync(results, "STOCK_fractional_input", async () =>
            {
                var vm = new ProductEditViewModel(ProductEditMode.Edit,
                    new Win7POS.Core.Models.ProductDetailsRow { Id = 1, Barcode = "00a B条码", Name = "Fractional", UnitPrice = 1500, StockQty = 1.234m },
                    new ProductsWorkflowService());
                var button = new System.Windows.Controls.Button { Command = vm.ConfirmCommand };
                Require(button.IsEnabled && vm.StockQtyInt == 1.234m, "fractional editor stock was altered or disabled");
                foreach (var invalid in new[] { "-1", "1.2345", "NaN", "2147483648" })
                {
                    vm.StockText = invalid;
                    await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.DataBind);
                    Require(!button.IsEnabled && !vm.IsValid, "invalid stock did not disable actual save button");
                    vm.StockText = "2.345";
                    await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.DataBind);
                    Require(button.IsEnabled && vm.StockQtyInt == 2.345m, "valid fractional stock did not enable save");
                }
                button.Command = null;
                await OfflineRecoverySmoke.RunAsync();
            });
            await CheckAsync(results, "F07_settings_rollback", async () =>
            {
                VerifyPaymentAmounts();
                VerifyIndependentTenderErrors(options);
                await VerifyPreferencesAsync(options);
                await VerifyCloseDuringPreferenceWriteAsync(options);
                var service = new PosWorkflowService();
                await service.SetPrinterSettingsAsync(new PosPrinterSettings { PrinterName = "before", Copies = 1, CashDrawerMode = "disabled" }, () => { }, "qa_fixture");
                var factory = new SqliteConnectionFactory(options);
                using (var conn = factory.Open())
                    conn.Execute(@"CREATE TRIGGER fail_printer_setting BEFORE UPDATE ON app_settings
WHEN NEW.key = 'printer.copies' BEGIN SELECT RAISE(ABORT, 'injected settings failure'); END;");
                var failed = false;
                try { await service.SetPrinterSettingsAsync(new PosPrinterSettings { PrinterName = "after", Copies = 2, CashDrawerMode = "disabled" }, () => { }, "qa_fixture"); }
                catch { failed = true; }
                using (var conn = factory.Open()) conn.Execute("DROP TRIGGER fail_printer_setting");
                Require(failed, "fault not injected");
                var actual = await service.GetPrinterSettingsAsync();
                Require(actual.PrinterName == "before" && actual.Copies == 1, "partially saved printer settings");
            });
            await CheckAsync(results, "F02_F03_workflow_stable_identity_batch_dispatcher", async () =>
            {
                var factory = new SqliteConnectionFactory(options);
                using (var conn = factory.Open())
                    conn.Execute("INSERT INTO products(barcode,name,unitPrice,is_active) VALUES('A','A',1000,1),('B','B',1000,1)");
                var service = new PosWorkflowService();
                await service.AddByBarcodeAsync("A");
                await service.ApplyCartDiscountPercentAsync(10);
                PosWorkflowSnapshot snapshot;
                using (var metrics = SqliteWorkMetrics.Begin())
                {
                    snapshot = await service.AddByBarcodeAsync("B");
                    Require(metrics.ProductCommands == 2 && metrics.Connections == 2, "scan query count is not constant");
                    Require(metrics.ProductCommandsOnCallingThread == 0, "SQLite ran on dispatcher");
                }
                Require(snapshot.Total == 1800, "workflow rewrote discount total");
                var older = snapshot;
                var bKey = snapshot.Lines.Single(x => x.Barcode == "B").LineKey;
                await service.RemoveLineAsync("A");
                snapshot = await service.SetQtyByLineAsync(bKey, 2);
                Require(snapshot.Lines.Single(x => x.Barcode == "B").Quantity == 2, "stable key missed B");
                await service.RemoveLineAsync("B");
                await service.AddByBarcodeAsync("B");
                snapshot = await service.SetQtyByLineAsync(bKey, 9);
                Require(snapshot.Lines.Single(x => x.Barcode == "B").Quantity == 1, "stale key changed a new line");
                using (var vm = new PosViewModel(service))
                {
                    vm.ApplyDiscountSnapshot(snapshot);
                    var rowNotifications = 0;
                    vm.CartItems[0].PropertyChanged += (_, __) => rowNotifications++;
                    vm.ApplyDiscountSnapshot(snapshot);
                    Require(rowNotifications == 0, "unchanged snapshot invalidated rendered cart rows");
                    vm.ApplyDiscountSnapshot(older);
                    Require(vm.CartItems.Count == 1 && vm.CartItems[0].Barcode == "B", "stale snapshot replaced current cart");
                }
            });
            await CheckAsync(results, "F05_same_clock_recovery_restart_active_cart", async () =>
            {
                using (var conn = new SqliteConnectionFactory(options).Open())
                    conn.Execute("INSERT OR IGNORE INTO products(barcode,name,unitPrice,is_active) VALUES('A','A',1000,1),('B','B',1000,1)");
                var fixedClock = new DateTimeOffset(2026, 9, 25, 12, 0, 0, TimeSpan.Zero);
                var service = new PosWorkflowService(() => fixedClock);
                await service.AddByBarcodeAsync("A");
                await service.ApplyLineDiscountByFinalPriceAsync("A", 650);
                var first = await service.SuspendCartAsync();
                await service.AddByBarcodeAsync("B");
                var second = await service.SuspendCartAsync();
                Require(first.HoldId != second.HoldId, "same-clock hold collision");
                await service.AddByBarcodeAsync("B");
                var refused = false;
                try { await service.RecoverHeldCartAsync(first.HoldId); } catch (InvalidOperationException) { refused = true; }
                Require(refused && (await service.GetSnapshotAsync()).Total == 1000, "active cart overwritten");
                await service.ClearCartAsync();
                var recovered = await service.RecoverHeldCartAsync(first.HoldId);
                Require(recovered.Total == 650, "held economics lost");
                var holds = new HeldCartRepository(new SqliteConnectionFactory(options));
                Require((await holds.ListHoldsAsync()).Any(x => x.HoldId == first.HoldId), "recovery deleted durable hold");
                var restarted = new PosWorkflowService();
                Require((await restarted.RecoverHeldCartAsync(first.HoldId)).Total == 650, "restart cannot recover hold");
                var session = (PosSession)typeof(PosWorkflowService).GetField("_session", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(restarted);
                Require(session.Lines.Single(x => x.Barcode == "A").ProductId.HasValue, "product identity missing");
                await restarted.SetQtyAsync("A", 2);
                var resuspended = await restarted.SuspendCartAsync();
                Require(resuspended.HoldId == first.HoldId && (await holds.LoadHoldLinesAsync(first.HoldId)).Single(x => x.Barcode == "A").Qty == 2, "resuspend duplicated or lost edited hold");
                var factory = new SqliteConnectionFactory(options);
                using (var conn = factory.Open()) conn.Execute("UPDATE products SET is_active=0 WHERE barcode='A'");
                var missingRefused = false;
                try { await restarted.RecoverHeldCartAsync(first.HoldId); } catch (InvalidOperationException) { missingRefused = true; }
                Require(missingRefused && (await holds.ListHoldsAsync()).Any(x => x.HoldId == first.HoldId), "disabled product lost hold");
                await new SettingsRepository(factory).SetStringAsync("pos.catalog.bound_shop_id", "different-shop");
                Require((await holds.ListHoldsAsync()).Count == 0, "foreign shop exposed holds");
                var foreignRefused = false;
                try { await holds.ClaimAsync(first.HoldId); } catch (InvalidOperationException) { foreignRefused = true; }
                Require(foreignRefused, "foreign shop recovered hold");
                foreignRefused = false;
                try { await holds.DeleteHoldAsync(first.HoldId); } catch (InvalidOperationException) { foreignRefused = true; }
                Require(foreignRefused, "stale foreign-shop selection deleted hold");
            });
            await CheckAsync(results, "F08_discount_preview_lifetime", async () =>
            {
                var vm = new DiscountViewModel("A", true, (_, __, ___, ____) => Task.FromResult(true),
                    new DiscountPreviewContext { Barcode = "A", Quantity = 3, OriginalUnitPrice = 101 });
                vm.ValueText = "50";
                Require(vm.PreviewFinalUnitPrice == 50 && vm.PreviewFinalLineTotal == 151, "half-peso preview differs from session");
                var weak = CreateDisposedDiscountViewModel();
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                Require(!weak.IsAlive, "discount view model retained by localization event");
                vm.Dispose();
                await Task.CompletedTask;
            });
            await CheckAsync(results, "P109_product_editor_late_render_close", async () =>
            {
                foreach (var closeDuringEvent in new[] { false, true })
                {
                    var model = new ProductEditViewModel(ProductEditMode.New, null, ProductsWorkflowService.CreateDefault());
                    var dialog = new ProductEditDialog(model) { Owner = DialogOwnerHelper.GetSafeOwner() };
                    try
                    {
                        dialog.Show();
                        if (closeDuringEvent) dialog.ContentRendered += (_, __) => dialog.Close();
                        else dialog.Close();
                        // Deliver the real virtual callback in both close/render orderings.
                        try
                        {
                            typeof(ProductEditDialog).GetMethod("OnContentRendered", BindingFlags.Instance | BindingFlags.NonPublic)
                                .Invoke(dialog, new object[] { EventArgs.Empty });
                        }
                        catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
                        Require(!dialog.IsVisible, "closed product editor became visible again");
                    }
                    finally { dialog.Close(); }
                }
                await Task.CompletedTask;
            });
            return (results.Count == 0 || results.Any(x => x.StartsWith("FAIL")) ? "FAIL" : "PASS") + Environment.NewLine + string.Join(Environment.NewLine, results);
        }

        private static async Task VerifyCloseDuringPreferenceWriteAsync(PosDbOptions options)
        {
            var service = new PosWorkflowService();
            var factory = new SqliteConnectionFactory(options);
            var prior = await service.GetCartViewModeAsync();
            using var vm = new PosViewModel(service);
            var language = new PreferenceFeedback();
            var cart = new PreferenceFeedback();
            var hub = new SettingsHubDialog { Owner = DialogOwnerHelper.GetSafeOwner() };
            hub.ObservePreferences(vm, language, cart);
            try
            {
                hub.Show();
                await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var version = cart.Begin();
                Task<bool> save;
                using (var db = factory.Open())
                {
                    db.Execute("BEGIN IMMEDIATE");
                    try
                    {
                        save = vm.SetCartViewModeAsync(CartViewMode.Grid);
                        Require(!save.IsCompleted && hub.CartViewDetail.Text.Contains(PosLocalization.T("settings.saving")),
                            "pending preference not visible in hub");
                        hub.Close();
                    }
                    finally { db.Execute("ROLLBACK"); }
                }
                cart.Complete(version, await save);
                var reopened = new SettingsHubDialog();
                try
                {
                    reopened.ObservePreferences(vm, language, cart);
                    Require(!hub.IsVisible && reopened.CartViewDetail.Text.Contains(PosLocalization.T("settings.cartView.grid")) &&
                        reopened.CartViewDetail.Text.Contains(PosLocalization.T("settings.saved")) &&
                        await new PosWorkflowService().GetCartViewModeAsync() == "grid",
                        "closing hub cancelled or misreported committed preference");
                }
                finally { reopened.Close(); }
            }
            finally
            {
                if (hub.IsVisible) hub.Close();
                hub.StopObserving();
                using var db = factory.Open();
                if (prior == null) db.Execute("DELETE FROM app_settings WHERE key=@key", new { key = AppSettingKeys.PosCartViewMode });
                else db.Execute("UPDATE app_settings SET value=@prior WHERE key=@key", new { key = AppSettingKeys.PosCartViewMode, prior });
            }
        }

        internal static async Task VerifyPreferencesAsync(PosDbOptions options)
        {
            var service = new PosWorkflowService();
            var factory = new SqliteConnectionFactory(options);
            var settings = new SettingsRepository(factory);
            var loc = PosLocalization.Current;
            var prior = loc.CurrentLanguage;
            var previousLanguage = await settings.GetStringAsync(AppSettingKeys.UiLanguage);
            var previousView = await service.GetCartViewModeAsync();
            using var vm = new PosViewModel(service);
            try
            {
                await loc.SetLanguageAsync(settings, "it");
                await vm.SetCartViewModeAsync(CartViewMode.Rows);
                using (var db = factory.Open())
                    db.Execute(@"CREATE TRIGGER reject_preference BEFORE UPDATE ON app_settings
WHEN (NEW.key='ui.language' AND NEW.value='en') OR (NEW.key='pos.cart.view_mode' AND NEW.value='grid')
BEGIN SELECT RAISE(ABORT,'synthetic preference failure'); END;");
                try
                {
                    bool rejected = false;
                    try { await loc.SetLanguageAsync(settings, "en"); }
                    catch (Microsoft.Data.Sqlite.SqliteException) { rejected = true; }
                    Require(rejected && loc.CurrentLanguage == "it" &&
                        CultureInfo.DefaultThreadCurrentUICulture.Name == "it-IT" &&
                        await settings.GetStringAsync(AppSettingKeys.UiLanguage) == "it", "language failure diverged");
                    Require(!await vm.SetCartViewModeAsync(CartViewMode.Grid) && vm.CartViewMode == CartViewMode.Rows &&
                        await service.GetCartViewModeAsync() == "rows", "cart failure diverged");
                }
                finally
                {
                    using var db = factory.Open();
                    db.Execute("DROP TRIGGER reject_preference");
                }

                var feedback = new PreferenceFeedback();
                var early = feedback.Begin();
                var late = feedback.Begin();
                Require(feedback.Complete(late, true) && !feedback.Complete(early, false) &&
                    feedback.StatusKey == "settings.saved", "old feedback replaced recent result");
                await Task.WhenAll(loc.SetLanguageAsync(settings, "en"), loc.SetLanguageAsync(settings, "es"),
                    vm.SetCartViewModeAsync(CartViewMode.Grid), vm.SetCartViewModeAsync(CartViewMode.Rows));
                Require(loc.CurrentLanguage == "es" && vm.CartViewMode == CartViewMode.Rows,
                    "last rapid preference lost");
                loc.SetLanguage("it");
                await loc.LoadAsync(new SettingsRepository(new SqliteConnectionFactory(options)));
                var reopened = new PosWorkflowService();
                Require(loc.CurrentLanguage == "es" && await reopened.GetCartViewModeAsync() == "rows",
                    "reopened preferences diverged");
            }
            finally
            {
                using var db = factory.Open();
                void Restore(string key, string value)
                {
                    if (value == null) db.Execute("DELETE FROM app_settings WHERE key=@key", new { key });
                    else db.Execute("UPDATE app_settings SET value=@value WHERE key=@key", new { key, value });
                }
                Restore(AppSettingKeys.UiLanguage, previousLanguage);
                Restore(AppSettingKeys.PosCartViewMode, previousView);
                loc.SetLanguage(prior);
            }
        }

        internal static void VerifyIndependentTenderErrors(PosDbOptions options)
        {
            using var db = new SqliteConnectionFactory(options).Open();
            string Snapshot() => db.ExecuteScalar<string>(@"SELECT
                (SELECT count(*) FROM sales) || '/' || (SELECT count(*) FROM sales_sync_outbox) ||
                '/' || ifnull((SELECT value FROM app_settings WHERE key='fiscal.boletaNumber'),'unset')");
            string before = Snapshot();
            foreach (var reverse in new[] { false, true })
            {
                // In reverse, card alone pays exactly. A card-over-balance error must not mask a lost rejection.
                int closed = 0, printed = 0;
                using var vm = new PaymentViewModel(reverse ? 50000000 : 2000, printFiscalToThermal:
                    (_, __) => { printed++; return Task.CompletedTask; });
                vm.RequestClose += ok => { if (ok) closed++; };
                void RejectBoth()
                {
                    vm.CashReceived = vm.CardAmount = "50000000";
                    vm.ActiveField = reverse ? PaymentActiveField.Card : PaymentActiveField.Cash;
                    vm.AppendDigitCommand.Execute("00");
                    vm.ActiveField = reverse ? PaymentActiveField.Cash : PaymentActiveField.Card;
                    vm.AppendDigitCommand.Execute("00");
                    Require(vm.CashReceived == "50000000" && vm.CardAmount == "50000000", "rejection changed tender");
                }
                RejectBoth();
                vm.ClearFieldCommand.Execute(null);
                vm.ConfirmCommand.Execute(null);
                Require(vm.CashReceived == (reverse ? "0" : "50000000") && vm.CardAmount == (reverse ? "50000000" : "0") &&
                    vm.Balance == PaymentBalance.Invalid && !vm.ConfirmCommand.CanExecute(null) && !vm.TryConfirm() &&
                    closed == 0 && printed == 0 && Snapshot() == before, "one cleared field released the other rejection");
                if (reverse) vm.CardAmount = "50000000"; else vm.CashReceived = "2000";
                Require(vm.IsValid && vm.TryConfirm() && closed == 1, "manual correction did not release confirmation");
                RejectBoth();
                vm.SetExactTotalCommand.Execute(null);
                Require(vm.IsValid && vm.CardAmount == "0" && vm.Balance == PaymentBalance.Exact, "exact replacement failed");
                RejectBoth();
                vm.PayAllCardCommand.Execute(null);
                Require(vm.IsValid && vm.CashReceived == "0" && vm.Balance == PaymentBalance.Exact, "card replacement failed");
            }
        }

        internal static void VerifyPaymentAmounts()
        {
            var draft = new PaymentReceiptDraft { ShopInfo = new Win7POS.Core.Receipt.ReceiptShopInfo() };
            using var vm = new PaymentViewModel(2000, draft);
            var original = vm.FiscalPreviewText;
            int notifications = 0;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.FiscalPreviewText)) notifications++; };
            void Check(string cash, string card, PaymentBalance balance, bool valid)
            {
                vm.CashReceived = cash;
                vm.CardAmount = card;
                Require(vm.Balance == balance && vm.IsValid == valid && vm.ConfirmCommand.CanExecute(null) == valid &&
                    !string.IsNullOrEmpty(vm.RestoOrMissingDisplay), "incorrect payment state " + balance);
            }
            Check("1500", "0", PaymentBalance.Missing, false);
            Require(vm.MissingAmountMinor == 500, "incorrect missing cash");
            Check("1000", "1500", PaymentBalance.CardExcess, false);
            Check("1000", "1000", PaymentBalance.Exact, true);
            Check("2500", "0", PaymentBalance.Change, true);
            Require(vm.ChangeDueMinor == 500, "incorrect change");
            Check("50000000", "0", PaymentBalance.Change, true);
            vm.AppendDigitCommand.Execute("00");
            Require(vm.CashReceived == "50000000" && !vm.TryConfirm(), "00 overflow accepted");
            Check("2147483647", "1", PaymentBalance.CardExcess, false);
            Require(vm.TotalPaidText == "2147483648", "tender sum wrapped");
            vm.AddQuickAmountCommand.Execute("1000");
            Require(vm.CashReceived == "2147483647" && vm.CardAmount == "1" && !vm.TryConfirm(), "invalid quick mutated payment");
            Check("2147483648", "1", PaymentBalance.Invalid, false);
            vm.AddQuickAmountCommand.Execute("500");
            Require(vm.CardAmount == "1" && !vm.TryConfirm(), "invalid manual amount accepted");
            Check("1000", "0", PaymentBalance.Missing, false);
            vm.AddQuickAmountCommand.Execute("1000");
            Require(vm.IsValid && vm.Balance == PaymentBalance.Exact, "quick correction blocked");
            Require(vm.FiscalPreviewText == original && notifications == 0, "tender rerendered fiscal preview");
            vm.NextBoletaNumber++;
            Require(vm.FiscalPreviewText != original && notifications == 1, "fiscal number stale");
            draft.ShopInfo.Name = "QA changed";
            vm.CashReceived = "2100";
            Require(vm.FiscalPreviewText.Contains("QA changed") && notifications == 2, "fiscal header stale");
        }

        internal static async Task CheckAsync(List<string> results, string name, Func<Task> test)
        {
            if (!string.IsNullOrEmpty(_scenario) && !string.Equals(_scenario, name, StringComparison.Ordinal)) return;
            TypedQaDiagnosticWriter.BeginScenario(name, "functional-completion");
            try { await test(); results.Add("PASS " + name); TypedQaDiagnosticWriter.CompleteScenario(true); }
            catch (Exception ex) { results.Add("FAIL " + name + " " + ex.Message); TypedQaDiagnosticWriter.CompleteScenario(false, ex); }
        }

        internal static void Require(bool value, string message,
            [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
            [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0)
        {
            TypedQaDiagnosticWriter.RecordAssertion(value, sourceFile: sourceFile, sourceLine: sourceLine);
            if (!value) throw new InvalidOperationException(message);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static WeakReference CreateDisposedDiscountViewModel()
        {
            var vm = new DiscountViewModel("A", true, (_, __, ___, ____) => Task.FromResult(true));
            var weak = new WeakReference(vm);
            vm.Dispose();
            return weak;
        }

    }
}

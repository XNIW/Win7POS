using System;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using Win7POS.Core.Models;
using Win7POS.Core.Pos;
using Win7POS.Core.Security;
using Win7POS.Data;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Infrastructure.Security;
using Win7POS.Wpf.Pos;
using Win7POS.Wpf.Pos.Online;
using Win7POS.Wpf.Products;

namespace Win7POS.Wpf.UiSmokeHarness
{
    internal static class FunctionalSaleSmoke
    {
        internal static async Task RunAsync()
        {
            var factory = new SqliteConnectionFactory(PosDbOptions.Default());
            var response = AuthorizationLeaseWpfSmoke.BuildResponse(true);
            var users = new UserRepository(factory);
            await users.UpsertRemoteStaffMirrorAsync(new RemoteStaffMirrorInput
            {
                Credential = "2468", CredentialVersion = response.Staff.CredentialVersion,
                DisplayName = response.Staff.DisplayName, RemoteRoleKey = response.Staff.RoleKey,
                RemoteShopId = response.Shop.ShopId, RemoteStaffId = response.Staff.StaffId,
                ShopCode = response.Shop.ShopCode, StaffCode = response.Staff.StaffCode
            });
            var store = new PosTrustedDeviceStore();
            store.SaveFirstLogin(response, "qa-functional-" + Guid.NewGuid().ToString("N"));
            await AuthorizationLeaseWpfSmoke.SeedCatalogSaleSafetyAsync(factory);
            var username = await users.FindTrustedRemoteStaffUsernameAsync(response.Shop.ShopId, response.Shop.ShopCode,
                response.Staff.StaffId, response.Staff.StaffCode, response.Staff.CredentialVersion);
            var op = new OperatorSession(users, new SecurityRepository(factory), new PosOfflineAuthorizationLeaseGuard(store, () => DateTimeOffset.UtcNow));
            FunctionalCompletionSmoke.Require(await op.LoginAsync(username, "2468") == LoginResult.Success, "offline login failed");
            await new ProductRepository(factory).UpsertAsync(new Product { Barcode = "SALE", Name = "Synthetic sale item", UnitPrice = 1000 }, ProductWriteOrigin.TestFixture);
            using (var conn = factory.Open()) conn.Execute("INSERT INTO product_meta(barcode,stock_qty) VALUES('SALE',10)");
            await CheckScannerQuantitiesAsync(op);
            await CheckFailedCartReadAsync(factory, op);
            using var products = new ProductsViewModel { SearchText = "SALE" };
            await products.LoadAsync();
            await products.CatalogStatsTask;
            FunctionalCompletionSmoke.Require(products.Items.Single(x => x.Barcode == "SALE").StockQty == 10, "starting stock mismatch");
            var service = new PosWorkflowService();
            await service.AddByBarcodeAsync("SALE");
            await service.ApplyLineDiscountByFinalPriceAsync("SALE", 650);
            var suspended = await service.SuspendCartAsync();
            await service.RecoverHeldCartAsync(suspended.HoldId);
            using (var conn = factory.Open()) conn.Execute("CREATE TRIGGER held_sale_fail BEFORE DELETE ON held_carts BEGIN SELECT RAISE(ABORT,'synthetic sale retry'); END");
            var failed = false;
            try { await service.CompleteSaleAsync(new PosPaymentInfo { CashAmountMinor = 650 }, op); }
            catch (SqliteException) { failed = true; }
            FunctionalCompletionSmoke.Require(failed, "sale fault not injected");
            using (var conn = factory.Open())
            {
                FunctionalCompletionSmoke.Require(conn.ExecuteScalar<long>("SELECT COUNT(*) FROM sales") == 0, "failed sale persisted");
                conn.Execute("DROP TRIGGER held_sale_fail");
            }
            var completed = await service.CompleteSaleAsync(new PosPaymentInfo { CashAmountMinor = 650 }, op);
            await products.LoadAsync();
            await products.CatalogStatsTask;
            FunctionalCompletionSmoke.Require(products.Items.Single(x => x.Barcode == "SALE").StockQty == 9, "Products re-entry retained pre-sale stock");
            FunctionalCompletionSmoke.Require(completed.TotalMinor == 650 && completed.Receipt42.Contains("650"), "sale/receipt amount mismatch");
            var restart = new PosWorkflowService();
            FunctionalCompletionSmoke.Require((await restart.GetHeldCartsAsync()).Count == 0, "restart re-exposed consumed hold");
            var csv = await restart.GetDailyCsvContentAsync(DateTime.Today);
            FunctionalCompletionSmoke.Require(csv.Contains(completed.SaleCode), "register/export omitted sale");
            using var verify = factory.Open();
            FunctionalCompletionSmoke.Require(verify.ExecuteScalar<long>("SELECT COUNT(*) FROM sales") == 1, "retry duplicated sale");
            FunctionalCompletionSmoke.Require(verify.ExecuteScalar<long>("SELECT COUNT(*) FROM sales_sync_outbox") == 1, "outbox count mismatch");
            FunctionalCompletionSmoke.Require(verify.ExecuteScalar<long>("SELECT stock_qty FROM product_meta WHERE barcode='SALE'") == 9, "stock decremented incorrectly");
            FunctionalCompletionSmoke.Require(verify.ExecuteScalar<long>("SELECT SUM(lineTotal) FROM sale_lines") == completed.TotalMinor, "persisted line totals differ");
            verify.Close();
            var ambiguous = new PosWorkflowService();
            await ambiguous.AddManualPriceAsync(100);
            op.SetAuthorizationUseTestHookForTesting((checkpoint, _) =>
            {
                if (checkpoint == "after_commit_before_return") throw new InvalidOperationException("synthetic lost commit response");
            });
            try { await ambiguous.CompleteSaleAsync(new PosPaymentInfo { CashAmountMinor = 100 }, op); }
            catch (InvalidOperationException ex) when (ex.Message == "synthetic lost commit response") { }
            finally { op.SetAuthorizationUseTestHookForTesting(null); }
            var changed = await ambiguous.AddManualPriceAsync(50);
            FunctionalCompletionSmoke.Require(changed.Total == 50, "already committed items survived into a changed cart after lost response");
            await ambiguous.CompleteSaleAsync(new PosPaymentInfo { CashAmountMinor = 50 }, op);
            using var final = factory.Open();
            FunctionalCompletionSmoke.Require(final.ExecuteScalar<long>("SELECT SUM(total) FROM sales") == 800, "ambiguous edit duplicated economic effects");
        }

        private static async Task CheckFailedCartReadAsync(SqliteConnectionFactory factory, IOperatorSession op)
        {
            var service = new PosWorkflowService();
            using var vm = new PosViewModel(service, permissionService: new PermissionService(op), operatorSession: op);
            async Task ScanAsync()
            {
                vm.BarcodeInput = "SALE";
                FunctionalCompletionSmoke.Require(vm.AddBarcodeCommand.CanExecute(null), "scanner disabled during details probe");
                vm.AddBarcodeCommand.Execute(null);
                await vm.ScannerSubmissionTask;
            }

            for (var prior = 0; prior <= 1; prior++)
            {
                var before = await service.GetSnapshotAsync();
                // Only the details projection reads StockQty as decimal. The valid
                // product lookup still succeeds. Restore the fixture before any other read.
                using (var conn = factory.Open())
                {
                    conn.Execute("UPDATE product_meta SET stock_qty=1e40 WHERE barcode='SALE'");
                    try { await ScanAsync(); }
                    finally { conn.Execute("UPDATE product_meta SET stock_qty=10 WHERE barcode='SALE'"); }
                }
                var failed = await service.GetSnapshotAsync();
                var displayed = vm.Total;
                var unchanged = vm.StatusToastSeverity == PosNoticeSeverity.Error &&
                    vm.CartItems.Count == prior && vm.ItemsCount == prior && displayed == prior * 1000 &&
                    failed.Total == displayed && failed.Lines.Sum(x => x.Quantity) == prior &&
                    failed.Lines.Select(x => x.LineKey).SequenceEqual(before.Lines.Select(x => x.LineKey));
                await ScanAsync();
                var retry = await service.GetSnapshotAsync();
                FunctionalCompletionSmoke.Require(unchanged && vm.CartItems.Count == 1 && vm.ItemsCount == prior + 1 &&
                    retry.Lines.Single().Quantity == prior + 1 && retry.Total == (prior + 1) * 1000 && vm.Total == retry.Total,
                    $"details failure with {prior} units: displayed {displayed}, cart {failed.Total}, retry {retry.Total} CLP");
            }
        }

        private static async Task CheckScannerQuantitiesAsync(IOperatorSession op)
        {
            var service = new PosWorkflowService();
            var permissions = new PermissionService(op);
            FunctionalCompletionSmoke.Require(permissions.Has(PermissionCodes.PosSell), "scanner fixture needs sell permission");
            using var vm = new PosViewModel(service, permissionService: permissions, operatorSession: op);
            async Task ScanAsync(string input, int expected)
            {
                vm.BarcodeInput = input;
                FunctionalCompletionSmoke.Require(vm.AddBarcodeCommand.CanExecute(null), "scanner disabled");
                vm.AddBarcodeCommand.Execute(null);
                await vm.ScannerSubmissionTask;
                var cart = await service.GetSnapshotAsync();
                FunctionalCompletionSmoke.Require(vm.ItemsCount == expected && cart.Lines.Sum(x => x.Quantity) == expected &&
                    cart.Total == 1000L * expected && vm.Total == cart.Total,
                    $"scan {input} expected {expected}, displayed {vm.ItemsCount}, cart {cart.Total} CLP");
            }

            await ScanAsync("100001*SALE", 0);
            vm.BarcodeInput = "100001";
            FunctionalCompletionSmoke.Require(vm.TryArmPendingQuantityFromBarcodeInput(), "manual quantity not armed");
            await ScanAsync("500", 0);
            await ScanAsync("SALE", 1);
            await ScanAsync("SALE", 2);
            await ScanAsync("100001*SALE", 2);
            vm.BarcodeInput = "100001";
            FunctionalCompletionSmoke.Require(vm.TryArmPendingQuantityFromBarcodeInput(), "barcode quantity not armed");
            await ScanAsync("SALE", 2);
            await ScanAsync("3*SALE", 3);
            await ScanAsync("2*UNKNOWN", 3);
            await ScanAsync("99999*SALE", 99999);
            await ScanAsync("+2", 99999);
            await ScanAsync("+1", 100000);
            await ScanAsync("4*SALE", 4);
            await ScanAsync("-9", 1);
        }
    }
}

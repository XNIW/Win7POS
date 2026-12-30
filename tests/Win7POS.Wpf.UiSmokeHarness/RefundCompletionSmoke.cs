using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Dapper;
using Win7POS.Core.Models;
using Win7POS.Core.Security;
using Win7POS.Data;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Infrastructure.Security;
using Win7POS.Wpf.Pos;
using Win7POS.Wpf.Pos.Dialogs;
using Win7POS.Wpf.Localization;
using Win7POS.Wpf.Pos.Online;
using Win7POS.Wpf.Printing;

namespace Win7POS.Wpf.UiSmokeHarness
{
    internal static class RefundCompletionSmoke
    {
        internal static async Task RunAsync()
        {
            var factory = new SqliteConnectionFactory(PosDbOptions.Default());
            var users = new UserRepository(factory);
            var response = AuthorizationLeaseWpfSmoke.BuildResponse(true);
            await users.UpsertRemoteStaffMirrorAsync(new RemoteStaffMirrorInput
            {
                Credential = "2468", CredentialVersion = response.Staff.CredentialVersion,
                DisplayName = response.Staff.DisplayName, RemoteRoleKey = response.Staff.RoleKey,
                RemoteShopId = response.Shop.ShopId, RemoteStaffId = response.Staff.StaffId,
                ShopCode = response.Shop.ShopCode, StaffCode = response.Staff.StaffCode
            });
            var store = new PosTrustedDeviceStore();
            store.SaveFirstLogin(response, "qa-refund-" + Guid.NewGuid().ToString("N"));
            await AuthorizationLeaseWpfSmoke.SeedCatalogSaleSafetyAsync(factory);
            var username = await users.FindTrustedRemoteStaffUsernameAsync(response.Shop.ShopId, response.Shop.ShopCode,
                response.Staff.StaffId, response.Staff.StaffCode, response.Staff.CredentialVersion);
            var op = new OperatorSession(users, new SecurityRepository(factory), new PosOfflineAuthorizationLeaseGuard(store, () => DateTimeOffset.UtcNow));
            Require(await op.LoginAsync(username, "2468") == LoginResult.Success, "refund fixture login failed");
            var safeStart = typeof(Win7POS.Wpf.App).GetProperty("IsSafeStart", BindingFlags.Static | BindingFlags.NonPublic);
            var setter = safeStart.GetSetMethod(true);
            var priorSafeStart = (bool)safeStart.GetValue(null);
            setter.Invoke(null, new object[] { false });
            try
            {
                for (var mode = 0; mode < 4; mode++)
                {
                    var service = new PosWorkflowService { DiscoverPrinters = Inventory };
                    var printer = new FixturePrinter { Fail = mode == 1 };
                    typeof(PosWorkflowService).GetField("_receiptPrinter", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(service, printer);
                    var inventory = SetPendingInventory(service);
                    var configure = service.SetPrinterSettingsAsync(new PosPrinterSettings { PrinterName = "QA_REFUND_PHYSICAL", ReceiptEnabled = true, Copies = 1, CashDrawerMode = "disabled" }, () => { }, "qa_fixture");
                    CompleteInventory(inventory);
                    await configure;
                    if (mode == 0) await new SettingsRepository(factory).SetStringAsync(Win7POS.Wpf.Infrastructure.AppSettingKeys.PosPrinterReceiptName, "MISSING");
                    await service.AddManualPriceAsync(100);
                    var sale = await service.CompleteSaleAsync(new PosPaymentInfo { CashAmountMinor = 100 }, op);
                    var preview = await service.BuildRefundPreviewAsync(sale.SaleId);
                    var grant = op.CaptureReversalAuthorizationGrant();
                    grant = op.ApproveReversalAuthorization(grant, PermissionCodes.PosRefund, true);
                    if (mode == 2) grant = op.ApproveReversalAuthorization(grant, PermissionCodes.PosVoidSale, true);
                    inventory = SetPendingInventory(service);
                    var refund = service.CreateRefundAsync(new RefundCreateRequest
                    {
                        OriginalSaleId = sale.SaleId,
                        IsFullVoid = mode == 2,
                        Lines = new List<RefundLineRequest> { new RefundLineRequest { OriginalLineId = preview.Lines.Single().OriginalLineId, QtyToRefund = 1 } },
                        Payment = new RefundPaymentInfo { CashMinor = 100 }
                    }, true, mode != 3, op, grant);
                    CompleteInventory(inventory);
                    var result = await refund;
                    using (var conn = factory.Open())
                    {
                        Require(conn.ExecuteScalar<long>("SELECT COUNT(*) FROM sales WHERE related_sale_id=@id", new { id = sale.SaleId }) == 1, "refund was not saved exactly once");
                        Require(conn.ExecuteScalar<long?>("SELECT operator_id FROM sales WHERE id=@id", new { id = result.RefundSaleId }) == op.CurrentUser.Id, "refund lost effective operator");
                    }
                    Require(printer.Calls == (mode == 0 || mode == 3 ? 0 : 1), "failure stage was not reached");
                    Require(result.RefundSaleId > 0 && result.TotalMinor == -100, "print failure affected accounting success");
                    Require(result.PrintStatus == (mode < 2 ? RefundPrintStatus.Failed : mode == 2 ? RefundPrintStatus.Accepted : RefundPrintStatus.NotRequested), "incorrect queue result");
                    Require((result.PrintError.Length > 0) == (mode < 2), "lost print error");
                    using (var vm = new PosViewModel(service, permissionService: new ReprintPermission()))
                    {
                        vm.ApplyRefundResult(result);
                        Require(vm.HasRefundReceipt && vm.ReprintRefundCommand.CanExecute(null), "saved refund retry unavailable");
                        Require(vm.StatusMessage.Contains(result.RefundSaleCode), "saved refund status lost identity");
                        if (mode < 2) Require(vm.StatusToastSeverity == Win7POS.Core.Pos.PosNoticeSeverity.Warning, "print failure shown as general success");
                        printer.Fail = false;
                        await new SettingsRepository(factory).SetStringAsync(Win7POS.Wpf.Infrastructure.AppSettingKeys.PosPrinterReceiptName, "QA_REFUND_PHYSICAL");
                        var callsBeforeRetry = printer.Calls;
                        var focusRequests = 0;
                        vm.FocusBarcodeRequested += () => focusRequests++;
                        inventory = SetPendingInventory(service);
                        var clock = System.Diagnostics.Stopwatch.StartNew();
                        vm.FocusBarcodeRequested += () => clock.Stop();
                        vm.ReprintRefundCommand.Execute(null);
                        vm.ReprintRefundCommand.Execute(null);
                        CompleteInventory(inventory);
                        await CartPerformanceRegressionSmoke.WaitAsync(() => !vm.IsBusy, "refund retry did not finish");
                        Require(printer.Calls == callsBeforeRetry + 1, "duplicate retry command submitted twice");
                        Require(focusRequests == 1 && !clock.IsRunning, "refund retry did not return scanner focus once");
                        Console.WriteLine("refund_retry_to_focus_request_ms=" + clock.ElapsedMilliseconds);
                        Require(vm.StatusToastSeverity == Win7POS.Core.Pos.PosNoticeSeverity.Success, "successful retry did not update status");
                    }
                    // Reopen and read the persisted document; printing never creates a movement.
                    var reopened = new PosWorkflowService { DiscoverPrinters = Inventory };
                    var reprint = new FixturePrinter();
                    typeof(PosWorkflowService).GetField("_receiptPrinter", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(reopened, reprint);
                    await new SettingsRepository(factory).SetStringAsync(Win7POS.Wpf.Infrastructure.AppSettingKeys.PosPrinterReceiptName, "QA_REFUND_PHYSICAL");
                    var originalReceipt = result.Receipt42;
                    Require(await reopened.GetReceiptPreviewBySaleIdAsync(result.RefundSaleId, true) == originalReceipt, "reopen changed persisted document");
                    inventory = SetPendingInventory(reopened);
                    var retry = reopened.PrintReceiptBySaleIdAsync(result.RefundSaleId, true);
                    CompleteInventory(inventory);
                    Require((await retry).IsQueued && reprint.Calls == 1 && reprint.LastText == originalReceipt &&
                        reprint.LastOptions.SaleCodeForBarcode == result.RefundSaleCode && reprint.DrawerCalls == 0,
                        "reopened refund changed text, barcode or drawer state");
                    if (mode == 0)
                    {
                        using var denied = new PosViewModel(reopened);
                        denied.ApplyRefundResult(result);
                        denied.ReprintRefundCommand.Execute(null);
                        Require(!denied.IsBusy && reprint.Calls == 1, "missing reprint permission reached output");
                        result.RefundSaleId = long.MaxValue;
                        using var missing = new PosViewModel(reopened, permissionService: new ReprintPermission());
                        missing.ApplyRefundResult(result);
                        missing.ReprintRefundCommand.Execute(null);
                        await CartPerformanceRegressionSmoke.WaitAsync(() => !missing.IsBusy, "missing receipt retry stuck");
                        Require(missing.StatusToastSeverity == Win7POS.Core.Pos.PosNoticeSeverity.Warning &&
                            missing.StatusMessage.Contains(result.RefundSaleCode) && reprint.Calls == 1, "missing sale was accepted");
                        var rejected = false;
                        try { await reopened.PrintReceiptTextAsync("  ", true, "EMPTY", explicitUserAction: true); }
                        catch (InvalidOperationException) { rejected = true; }
                        Require(rejected && reprint.Calls == 1, "empty preview was accepted");
                    }
                    using (var conn = factory.Open()) Require(conn.ExecuteScalar<long>("SELECT COUNT(*) FROM sales WHERE related_sale_id=@id", new { id = sale.SaleId }) == 1, "reprint duplicated refund");
                }
                await VerifyPartialReturnsAsync(factory, op);
                await VerifyPaymentDocumentsAsync(factory, op);
                await VerifyCheckoutAsync(factory, op);
            }
            finally { setter.Invoke(null, new object[] { priorSafeStart }); }
        }

        private static async Task VerifyCheckoutAsync(SqliteConnectionFactory factory, OperatorSession op)
        {
            const string scan = "QA-AFTER-TIMEOUT";
            await new ProductRepository(factory).UpsertAsync(
                new Product { Barcode = scan, Name = scan, UnitPrice = 123 }, ProductWriteOrigin.TestFixture);
            var permissions = new PermissionService(op);
            foreach (var scenario in new[] { "cash", "mixed", "card", "queued", "timeout", "flag" })
            {
                var enabled = scenario == "queued" || scenario == "timeout" || scenario == "flag";
                var cash = scenario == "card" ? 0 : scenario == "mixed" ? 800 : 2000;
                var printer = new FixturePrinter();
                if (scenario == "timeout")
                    printer.Pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var service = new PosWorkflowService { DiscoverPrinters = Inventory };
                typeof(PosWorkflowService).GetField("_receiptPrinter", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(service, printer);
                await service.SetPrinterSettingsAsync(new PosPrinterSettings
                {
                    ReceiptEnabled = enabled, AutoPrint = false, PrinterName = "QA_REFUND_PHYSICAL",
                    Copies = 1, CashDrawerMode = "disabled"
                }, () => { }, "qa_fixture");
                var before = await service.GetFiscalBoletaNumberAsync();
                string code = null;
                long created = 0;
                bool defaults = false, choices = false;
                using var pos = new PosViewModel(service, permissions, op, payment =>
                {
                    code = payment.SaleCode;
                    created = payment.CreatedAtMs;
                    defaults = payment.CashAmountMinor == 2000 && payment.CardAmountMinor == 0 &&
                        payment.AutoPrintFiscalBoleta && !payment.ShouldPrint && payment.NextBoletaNumber == before + 1;
                    if (scenario == "card") payment.PayAllCardCommand.Execute(null);
                    if (scenario == "mixed") { payment.CashReceived = "800"; payment.CardAmount = "1200"; }
                    var expected = !enabled && cash > 0 ? PosLocalization.T("payment.boletaDisabled") : string.Empty;
                    choices = payment.PrintWarning == expected && payment.ConfirmCommand.CanExecute(null);
                    if (!enabled)
                    {
                        payment.ShouldPrint = true;
                        choices &= payment.PrintWarning == PosLocalization.T(cash > 0 ? "payment.bothDisabled" : "payment.receiptDisabled");
                        payment.ShouldPrint = false;
                        choices &= payment.PrintWarning == expected;
                    }
                    return Task.FromResult(true);
                });
                pos.StartInitialize();
                await pos.InitializationTask;
                Require(pos.IsInitialized && permissions.Has(PermissionCodes.PosPay), "checkout initialization");
                pos.ApplyDiscountSnapshot(await service.AddManualPriceAsync(2000));
                using var connection = factory.Open();
                var count = connection.ExecuteScalar<long>("SELECT COUNT(*) FROM sales");
                if (scenario == "flag")
                    connection.Execute("CREATE TRIGGER qa_block_flag BEFORE UPDATE OF pdf_printed ON sales BEGIN SELECT RAISE(ABORT,'QA flag'); END");
                try
                {
                    var pay = (Task)typeof(PosViewModel).GetMethod("PayAsync", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pos, null);
                    if (printer.Pending != null)
                    {
                        await CartPerformanceRegressionSmoke.WaitAsync(() => printer.Started || pay.IsCompleted, "payment did not start");
                        Require(!pay.IsCompleted && printer.Calls == 1, "slow print not reached");
                        await service.GetSnapshotAsync();
                        printer.Pending.SetException(new TimeoutException());
                    }
                    await pay;
                }
                finally
                {
                    if (scenario == "flag") connection.Execute("DROP TRIGGER qa_block_flag");
                }
                Require(defaults && choices && code != null && pos.StatusMessage.Contains(code), "payment defaults or outcome " + scenario);
                var queued = scenario == "queued";
                if (scenario == "flag")
                    Require(pos.StatusMessage.Contains(PosLocalization.F("printer.fiscalPrintedStatusSaveWarning", before + 1)), "flag failure hidden");
                if (scenario == "timeout")
                {
                    Require(pos.StatusMessage.Contains(PosLocalization.T("printer.uncertain")), "timeout hidden");
                    pos.DismissStatusToastCommand.Execute(null);
                    Require(!pos.IsStatusToastVisible, "toast not dismissed");
                    pos.BarcodeInput = scan;
                    pos.AddBarcodeCommand.Execute(null);
                    await pos.ScannerSubmissionTask;
                    Require(pos.Total == 123 && !pos.StatusMessage.Contains(code), "scan did not replace payment notice");
                }
                if (scenario == "timeout" || scenario == "flag")
                {
                    Require(pos.HasPrintCheck, "lost print incident " + scenario);
                    pos.RecallPrintCheckCommand.Execute(null);
                    var advice = scenario == "timeout" ? PosLocalization.T("printer.uncertain")
                        : PosLocalization.F("printer.fiscalPrintedStatusSaveWarning", before + 1);
                    Require(pos.StatusMessage.Contains(code) && pos.StatusMessage.Contains(advice), "missing print advice");
                }
                else Require(!pos.HasPrintCheck, "spurious uncertainty");
                var reopened = new PosWorkflowService { DiscoverPrinters = Inventory };
                typeof(PosWorkflowService).GetField("_receiptPrinter", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(reopened, printer);
                var csv = await reopened.GetDailyCsvContentAsync(DateTimeOffset.FromUnixTimeMilliseconds(created).LocalDateTime.Date);
                var rows = csv.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                Require(rows[0] == "saleId;code;kind;related_sale_id;createdAt;total;paidCash;paidCard;change;pdf_printed;document_status", "CSV schema");
                var row = rows.Select(line => line.Split(';')).Single(columns => columns[1] == code);
                var status = queued ? "boleta_termica_stampata" : cash == 0 ? "non_stampata_policy_carta" : "non_stampata_contanti";
                Require(row.Length == 11 && row[9] == (queued ? "1" : "0") && row[10] == status, "CSV outcome " + scenario);
                if (enabled) await VerifyRegisterAsync(reopened, op, code, queued);
                Require(connection.ExecuteScalar<long>("SELECT COUNT(*) FROM sales") == count + 1 &&
                    connection.ExecuteScalar<long>("SELECT pdf_printed FROM sales WHERE code=@code", new { code }) == (queued ? 1 : 0) &&
                    await reopened.GetFiscalBoletaNumberAsync() == before + (cash > 0 ? 1 : 0) &&
                    printer.Calls == (enabled ? 1 : 0) && printer.DrawerCalls == 0, "checkout effects " + scenario);
            }
        }

        private static async Task VerifyRegisterAsync(PosWorkflowService service, OperatorSession op, string code, bool queued)
        {
            // The synthetic shop has no analytical time policy. Use the operator-scoped
            // native list and the same document status formatter as the analytical detail.
            var permissions = new PermissionService(op);
            permissions.Demand(PermissionCodes.RegisterView, "QA register");
            using var register = new SalesRegisterViewModel(service, true, permissions, isRefundScanMode: true,
                canViewAll: false, forceOperatorId: op.CurrentUser.Id, operatorSession: op);
            register.Filter = SalesRegisterFilter.Ultimi7Giorni;
            await CartPerformanceRegressionSmoke.WaitAsync(() => !register.IsBusy, "register load");
            var row = register.SalesList.SingleOrDefault(x => x.SaleCode == code);
            Require(register.RegisterNumbersVisible && row != null, "authorized sale unavailable");
            register.SelectedSale = row;
            await CartPerformanceRegressionSmoke.WaitAsync(() => !register.IsPreviewLoading, "register detail");
            Require(register.DetailSummary.Contains(PosLocalization.F("sales.checkBeforeReprint", code)) &&
                register.DetailSummary.Contains(PosLocalization.T(queued ? "sales.documentPrinted" : "sales.documentNotPrintedCash")) &&
                register.HasReceiptPreview, "persisted sale, print advice or status lost on reopen");
        }

        private static async Task VerifyPaymentDocumentsAsync(SqliteConnectionFactory factory, OperatorSession op)
        {
            var service = new PosWorkflowService { DiscoverPrinters = Inventory };
            var printer = new FixturePrinter();
            typeof(PosWorkflowService).GetField("_receiptPrinter", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(service, printer);
            await service.SetPrinterSettingsAsync(new PosPrinterSettings
            {
                ReceiptEnabled = true, PrinterName = "QA_REFUND_PHYSICAL", Copies = 2
            }, () => { }, "qa_fixture");
            using var pos = new PosViewModel(service, permissionService: new ReprintPermission());
            foreach (var cash in new[] { 100, 0, 40 })
            foreach (var flags in Enumerable.Range(0, 4))
            foreach (var failFirst in new[] { false, true })
            {
                var receipt = (flags & 1) != 0;
                var autoFiscal = (flags & 2) != 0;
                var fiscal = autoFiscal && cash > 0;
                if (failFirst && !receipt && !fiscal) continue;
                pos.UseReceipt42 = cash != 40;
                var before = await service.GetFiscalBoletaNumberAsync();
                var number = fiscal ? await service.ReserveFiscalBoletaNumberAsync(before + 1) : before + 1;
                await service.AddManualPriceAsync(100);
                var sale = await service.CompleteSaleAsync(new PosPaymentInfo { CashAmountMinor = cash, CardAmountMinor = 100 - cash }, op);
                var draft = new PaymentReceiptDraft
                {
                    SaleCode = sale.SaleCode, CreatedAtMs = sale.CreatedAtMs, UseReceipt42 = pos.UseReceipt42,
                    NextBoletaNumber = number, ShopInfo = await service.GetShopInfoAsync()
                };
                var attempts = 0;
                string sent = null;
                printer.Fail = failFirst;
                printer.Calls = 0;
                using var payment = new PaymentViewModel(100, draft, async (text, code) =>
                {
                    attempts++;
                    sent = text;
                    var submission = await service.PrintReceiptTextAsync(text, pos.UseReceipt42, "FISCAL_" + code,
                        isFiscalPrint: true, automaticAfterSale: true);
                    submission.RequireQueued();
                })
                {
                    CashReceived = cash.ToString(), CardAmount = (100 - cash).ToString(),
                    ShouldPrint = receipt, AutoPrintFiscalBoleta = autoFiscal
                };
                await pos.PrintReceiptAsync(payment, sale);
                Require(printer.Calls == (receipt ? 1 : 0) + (fiscal ? 1 : 0) && attempts == (fiscal ? 1 : 0) &&
                    printer.DrawerCalls == 0, "wrong receipt/fiscal attempts or duplicate drawer");
                if (receipt) Require(printer.FirstText == (pos.UseReceipt42 ? sale.Receipt42 : sale.Receipt32), "receipt payload changed");
                if (fiscal) Require(sent == payment.FiscalPreviewText, "boleta preview changed");
                if (receipt || fiscal)
                    Require(printer.LastOptions.Copies == 2 && printer.LastOptions.SaleCodeForBarcode == sale.SaleCode &&
                        printer.LastOptions.CharactersPerLine == (pos.UseReceipt42 ? 42 : 32), "copies, code or width changed");
                Require(pos.StatusMessage.Contains(sale.SaleCode) &&
                    (pos.StatusToastSeverity == Win7POS.Core.Pos.PosNoticeSeverity.Warning) == failFirst,
                    "sale identity or first failure was overwritten");
                Require(await service.GetFiscalBoletaNumberAsync() == (fiscal ? number : before), "printing renumbered the boleta");
                using var conn = factory.Open();
                Require(conn.ExecuteScalar<long>("SELECT COUNT(*) FROM sales WHERE code=@code", new { code = sale.SaleCode }) == 1 &&
                    conn.ExecuteScalar<long>("SELECT pdf_printed FROM sales WHERE id=@id", new { id = sale.SaleId }) ==
                    (fiscal && (!failFirst || receipt) ? 1 : 0), "sale count or fiscal flag changed");
            }

            printer.Fail = false;
            foreach (var tag in new[] { "VMYAGRISVRGR", "LAST_VMYAGRISVRGR", "SALE_VMYAGRISVRGR", "FISCAL_VMYAGRISVRGR", "REFUND_RMYAGRISVRGR" })
            {
                await service.PrintReceiptTextAsync("QA BASE36", true, tag, isFiscalPrint: tag.StartsWith("FISCAL_"), explicitUserAction: true);
                var barcode = printer.LastOptions.SaleCodeForBarcode;
                Require(barcode == tag.Substring(tag.Length - 12), "all-letter base36 sale lost its barcode");
                using var image = Code128Renderer.Render(barcode);
                Require(image != null && image.Width > 0, "Code128 rendering failed");
            }

            // USB can disconnect without the spooler rejecting the job. Only queue acceptance is known.
            printer.Pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = service.PrintReceiptTextAsync("QA USB", false, "SALE_V123", explicitUserAction: true);
            await CartPerformanceRegressionSmoke.WaitAsync(() => printer.Started, "slow print not reached");
            await service.GetSnapshotAsync();
            Require(!pending.IsCompleted, "slow submission blocked POS work");
            printer.Pending.SetResult(true);
            var queued = await pending;
            Require(queued.IsQueued && queued.Message == PosLocalization.F("printer.queued", "QA_REFUND_PHYSICAL"), "claimed physical output");
            Require(PosPrintResult.Failure(new TimeoutException()).Outcome == PrintOutcome.Uncertain &&
                PosPrintResult.Failure(new PrintSubmissionException(new Exception())).Outcome == PrintOutcome.Uncertain,
                "driver failure treated as safe to resend");
        }

        private static async Task VerifyPartialReturnsAsync(SqliteConnectionFactory factory, OperatorSession op)
        {
            const string barcode = "PARTIAL-HISTORICAL";
            var products = new ProductRepository(factory);
            var product = new Product { Barcode = barcode, Name = "Historical price", UnitPrice = 101 };
            await products.UpsertAsync(product, ProductWriteOrigin.TestFixture);
            using (var conn = factory.Open()) conn.Execute("INSERT INTO product_meta(barcode,stock_qty) VALUES(@barcode,10)", new { barcode });
            var service = new PosWorkflowService();
            await service.AddByBarcodeAsync(barcode);
            await service.SetQtyAsync(barcode, 3);
            var discounted = await service.ApplyCartDiscountPercentAsync(50);
            var sold = await service.CompleteSaleAsync(new PosPaymentInfo { CashAmountMinor = discounted.Total }, op);
            Require(sold.TotalMinor == discounted.Total && sold.TotalMinor == 151, "saved amount differs from established discount rounding");
            product.UnitPrice = 999;
            await products.UpsertAsync(product, ProductWriteOrigin.TestFixture);
            var sales = new SaleRepository(factory);
            var returned = 0L;
            for (var index = 0; index < 3; index++)
            {
                var preview = await service.BuildRefundPreviewAsync(sold.SaleId);
                var line = preview.Lines.Single();
                Require(line.UnitPriceMinor == 101 && line.RemainingQty == 3 - index, "return lost historical price or remaining quantity");
                var amount = -Win7POS.Core.Pos.ReversalEconomicsPolicy.Calculate(
                    await sales.GetReversalEconomicsSnapshotAsync(sold.SaleId), 101).NetClp;
                var grant = op.ApproveReversalAuthorization(op.CaptureReversalAuthorizationGrant(), PermissionCodes.PosRefund, true);
                var result = await service.CreateRefundAsync(new RefundCreateRequest
                {
                    OriginalSaleId = sold.SaleId,
                    Lines = new List<RefundLineRequest> { new RefundLineRequest { OriginalLineId = line.OriginalLineId, QtyToRefund = 1, UnitPriceMinor = 999 } },
                    Payment = new RefundPaymentInfo { CashMinor = amount }
                }, true, false, op, grant);
                returned -= result.TotalMinor;
            }
            Require(returned == sold.TotalMinor, "partial allocation did not return exactly the saved net amount");
            var lastPreview = await service.BuildRefundPreviewAsync(sold.SaleId);
            var excessDenied = false;
            try
            {
                await service.CreateRefundAsync(new RefundCreateRequest
                {
                    OriginalSaleId = sold.SaleId,
                    Lines = new List<RefundLineRequest> { new RefundLineRequest { OriginalLineId = lastPreview.Lines.Single().OriginalLineId, QtyToRefund = 1 } },
                    Payment = new RefundPaymentInfo { CashMinor = 1 }
                }, true, false, op, op.ApproveReversalAuthorization(op.CaptureReversalAuthorizationGrant(), PermissionCodes.PosRefund, true));
            }
            catch (InvalidOperationException) { excessDenied = true; }
            Require(excessDenied, "return exceeded original sold quantity");
            using (var conn = factory.Open())
            {
                Require(conn.ExecuteScalar<long>("SELECT COUNT(*) FROM sales WHERE related_sale_id=@id", new { id = sold.SaleId }) == 3, "excess return persisted");
                Require(conn.ExecuteScalar<long>("SELECT stock_qty FROM product_meta WHERE barcode=@barcode", new { barcode }) == 10, "partial returns did not restore stock once");
            }
        }

        private static TaskCompletionSource<IReadOnlyList<InstalledPrinterInfo>> SetPendingInventory(PosWorkflowService service)
        {
            var pending = new TaskCompletionSource<IReadOnlyList<InstalledPrinterInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
            typeof(PosWorkflowService).GetField("_printerDiscoveryTask", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(service, pending.Task);
            return pending;
        }
        private static void CompleteInventory(TaskCompletionSource<IReadOnlyList<InstalledPrinterInfo>> pending) => pending.SetResult(Inventory());
        private static IReadOnlyList<InstalledPrinterInfo> Inventory() =>
            new[] { new InstalledPrinterInfo { Name = "QA_REFUND_PHYSICAL", OutputKind = PrinterOutputKind.Physical, IsInventoryFresh = true, IsAvailable = true } };

        private sealed class FixturePrinter : IReceiptPrinter
        {
            internal bool Fail;
            internal int Calls, DrawerCalls;
            internal ReceiptPrintOptions LastOptions;
            internal string FirstText, LastText;
            internal TaskCompletionSource<bool> Pending;
            internal volatile bool Started;
            public Task PrintAsync(string text, ReceiptPrintOptions options)
            {
                if (Calls++ == 0) FirstText = text;
                LastText = text;
                LastOptions = options;
                if (Fail && Calls == 1) throw new InvalidOperationException("injected queue rejection");
                if (Pending != null) Started = true;
                return Pending?.Task ?? Task.CompletedTask;
            }
            public Task OpenCashDrawerAsync(ReceiptPrintOptions options) { DrawerCalls++; return Task.CompletedTask; }
        }
        private sealed class ReprintPermission : IPermissionService
        {
            public bool Has(string code) => code == PermissionCodes.PosReprintReceipt;
            public bool CanOverride(string code) => false;
            public void Demand(string code, string operation)
            {
                if (!Has(code)) throw new InvalidOperationException("fixture permission denied");
            }
        }
        private static void Require(bool value, string reason) => FunctionalCompletionSmoke.Require(value, reason);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Dapper;
using Win7POS.Core.Hardware;
using Win7POS.Data;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Infrastructure.Security;
using Win7POS.Wpf.Localization;
using Win7POS.Wpf.Pos;
using Win7POS.Wpf.Pos.Dialogs;
using Win7POS.Wpf.Printing;

namespace Win7POS.Wpf.UiSmokeHarness
{
    internal static class HardwareSettingsSmoke
    {
        internal static async Task RunAsync()
        {
            var factory = new SqliteConnectionFactory(PosDbOptions.Default());
            var settings = new SettingsRepository(factory);
            var repository = new HardwareSettingsRepository(settings);
            var prior = await repository.LoadAsync();
            var model = new HardwareSettings { ReceiptProfile = ReceiptProfile.Thermal58mm32col };
            model.Scanner.Terminator = ScannerTerminator.EnterOrTab;
            model.Scanner.Prefix = "]C1"; model.Scanner.Suffix = "#";
            await repository.SaveAsync(model, "qa_fixture", () => { });
            var barcode = "001 HW " + Guid.NewGuid().ToString("N");
            using (var conn = factory.Open()) conn.Execute("INSERT INTO products(barcode,name,unitPrice,is_active) VALUES(@barcode,'Hardware scanner fixture',1000,1)", new { barcode });
            var service = new PosWorkflowService();
            try
            {
                using (var dialogVm = new PrinterSettingsViewModel())
                {
                    await VerifyQueueFeedbackAsync(dialogVm);
                    await VerifyPrinterLoadingAsync();
                    dialogVm.LoadScannerSettings(model.Scanner);
                    long productsBefore, salesBefore;
                    using (var conn = factory.Open()) { productsBefore = conn.ExecuteScalar<long>("SELECT COUNT(*) FROM products"); salesBefore = conn.ExecuteScalar<long>("SELECT COUNT(*) FROM sales"); }
                    dialogVm.CompleteScannerTest("]C1" + barcode + "#", ScannerTerminator.Tab, 12);
                    Require(dialogVm.ScannerNormalized == "", "disarmed scanner test accepted input");
                    dialogVm.ArmScannerTestCommand.Execute(null);
                    dialogVm.CompleteScannerTest("]C1" + barcode + "#", ScannerTerminator.Tab, 12);
                    Require(dialogVm.ScannerNormalized == barcode && !dialogVm.ScannerTestArmed, "armed scanner test did not normalize one scan");
                    dialogVm.CompleteScannerTest("]C1changed#", ScannerTerminator.Enter, 4);
                    Require(dialogVm.ScannerNormalized == barcode, "scanner test accepted a second submit without arming");
                    Require((await service.GetSnapshotAsync()).Lines.Count == 0, "isolated scanner test changed cart");
                    using (var conn = factory.Open())
                    {
                        Require(productsBefore == conn.ExecuteScalar<long>("SELECT COUNT(*) FROM products"), "isolated test changed catalog");
                        Require(salesBefore == conn.ExecuteScalar<long>("SELECT COUNT(*) FROM sales"), "isolated test changed sales");
                        Require(conn.ExecuteScalar<long>("SELECT COUNT(*) FROM app_settings WHERE value LIKE @barcode", new { barcode = "%" + barcode + "%" }) == 0, "test barcode persisted in settings");
                    }
                    dialogVm.CashDrawerEnabled = true;
                    dialogVm.PrinterName = "QA_DRAWER_A";
                    dialogVm.CashDrawerPrinterName = "";
                    dialogVm.RecordDrawerCommandSent(true);
                    dialogVm.ConfirmDrawerTestCommand.Execute(null);
                    Require(dialogVm.DrawerHealth != PosLocalization.T("hardware.configuredNeedsTest"), "confirmed drawer observation was not recorded");
                    dialogVm.PrinterName = "QA_DRAWER_B";
                    Require(dialogVm.DrawerHealth == PosLocalization.T("hardware.configuredNeedsTest") && !dialogVm.ConfirmDrawerTestCommand.CanExecute(null), "receipt fallback queue inherited a different drawer queue's physical test");
                }
                using (var vm = new PosViewModel(service, permissionService: new FixturePermissionService()))
                {
                    var add = typeof(PosViewModel).GetMethod("AddBarcodeAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                    vm.BarcodeInput = "]C1" + barcode + "#";
                    var first = (Task)add.Invoke(vm, null);
                    var second = (Task)add.Invoke(vm, null);
                    await Task.WhenAll(first, second);
                    var snapshot = await service.GetSnapshotAsync();
                    Require(snapshot.Lines.Count == 1 && snapshot.Lines[0].Quantity == 1, "one scan submitted twice");
                    long productsBefore;
                    using (var conn = factory.Open()) productsBefore = conn.ExecuteScalar<long>("SELECT COUNT(*) FROM products");
                    vm.BarcodeInput = "INVALID MISSING PREFIX";
                    await (Task)add.Invoke(vm, null);
                    using (var conn = factory.Open()) Require(productsBefore == conn.ExecuteScalar<long>("SELECT COUNT(*) FROM products"), "invalid scan reached quick-create");
                    Require((await service.GetSnapshotAsync()).Lines.Single().Quantity == 1, "invalid scan changed cart");
                    vm.BarcodeInput = "2*" + barcode;
                    await (Task)add.Invoke(vm, null);
                    Require((await service.GetSnapshotAsync()).Lines.Single().Quantity == 2, "scanner affixes blocked explicit quantity/barcode command");
                    vm.BarcodeInput = "=3";
                    await (Task)add.Invoke(vm, null);
                    Require((await service.GetSnapshotAsync()).Lines.Single().Quantity == 3, "scanner affixes blocked selected-line quantity command");
                    vm.BarcodeInput = "1500";
                    await (Task)add.Invoke(vm, null);
                    Require((await service.GetSnapshotAsync()).Lines.Any(line => line.Barcode == "MANUAL:1500" && line.UnitPrice == 1500), "scanner affixes blocked existing numeric CLP price command");
                    var updated = model.Copy(); updated.Scanner.Terminator = ScannerTerminator.Tab; updated.ReceiptProfile = ReceiptProfile.Thermal80mm42col;
                    await repository.SaveAsync(updated, "qa_fixture", () => { });
                    await CartPerformanceRegressionSmoke.WaitAsync(() => vm.AcceptsScannerTerminator(ScannerTerminator.Tab) && !vm.AcceptsScannerTerminator(ScannerTerminator.Enter) && vm.UseReceipt42, "hardware live apply did not use committed snapshot");
                    var denied = false;
                    try { await service.SetPrinterSettingsAsync(PosPrinterSettings.FromHardwareSettings(model)); }
                    catch (InvalidOperationException) { denied = true; }
                    Require(denied, "hardware service allowed configuration without authorization");
                }
                await CheckHardwareOutputAuthorizationAsync(service);
            }
            finally { await repository.SaveAsync(prior, "qa_fixture", () => { }); }
        }
        internal static async Task VerifyPrinterLoadingAsync()
        {
            var queue = new InstalledPrinterInfo { Name = "QA_A", IsAvailable = true,
                IsInventoryFresh = true, OutputKind = PrinterOutputKind.Physical };
            IReadOnlyList<InstalledPrinterInfo> list = new[] { queue };
            var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var active = true;
            using var vm = new PrinterSettingsViewModel { ReceiptEnabled = true, PrinterName = queue.Name };
            vm.ConfigureLoading(async wide =>
            {
                if (wide) await waiting.Task;
                return wide ? "42" : "32";
            }, () => active);
            vm.RefreshPrintersRequested += () => vm.LoadInventoryAsync(async () =>
            {
                await waiting.Task;
                return (list, true);
            });
            vm.BeginLoading();
            var firstPreview = vm.ActivePreview;
            Require(!vm.ActiveRefreshOperation.IsCompleted && vm.CancelCommand.CanExecute(null) &&
                !vm.ConfirmCommand.CanExecute(null) && !vm.CanTestPrint && !vm.CanTestCashDrawer,
                "discovery blocked close or allowed an unverified operation");
            vm.PrinterName = "QA_B";
            vm.ReceiptProfile = ReceiptProfile.Thermal58mm32col;
            await vm.ActivePreview;
            waiting.SetResult(true);
            await Task.WhenAll(firstPreview, vm.ActiveRefreshOperation);
            Require(vm.TestReceiptPreview == "32" && vm.InstalledPrinters.Count == 0 &&
                vm.PrinterName == "QA_B" && !vm.CanTestPrint, "old queue or profile published");
            vm.RefreshPrintersCommand.Execute(null);
            await vm.ActiveRefreshOperation;
            Require(vm.PrinterName == "QA_B" && !vm.CanTestPrint, "discovery replaced missing selection");
            vm.PrinterName = "QA_A";
            await vm.ActivePreview;
            Require(vm.CanTestPrint && vm.ConfirmCommand.CanExecute(null), "valid queue not usable");
            queue.IsOffline = true;
            Require(!vm.CanTestPrint && !vm.ConfirmCommand.CanExecute(null) &&
                vm.SelectedPrinterSummary.Contains(PosLocalization.T("printer.offlineStatusLabel")), "offline not distinct");
            queue.IsOffline = false;
            vm.ReplaceInstalledPrinters(Array.Empty<InstalledPrinterInfo>());
            Require(vm.SelectedPrinterSummary == PosLocalization.T("printer.emptyQueues"), "empty not distinct");
            vm.ReplaceInstalledPrinters(list, false);
            Require(!vm.CanTestPrint && vm.SelectedPrinterSummary == PosLocalization.T("printer.staleQueues"), "cache trusted");
            var late = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = vm.LoadInventoryAsync(async () => { await late.Task; return (list, true); });
            active = false;
            late.SetResult(true);
            await pending;
            active = true;
            Require(!vm.CanTestPrint, "late discovery changed operator context");
            using var failed = new PrinterSettingsViewModel { PrinterName = queue.Name, ReceiptEnabled = true };
            failed.ConfigureLoading(_ => Task.FromException<string>(new InvalidOperationException("synthetic")), () => true);
            failed.BeginLoading();
            await failed.ActivePreview;
            failed.ReplaceInstalledPrinters(list);
            Require(!failed.CanTestPrint && failed.CancelCommand.CanExecute(null), "failed preview allowed test");
            failed.Dispose();
            Require(!failed.IsCurrent && !failed.CanTestPrint, "disposed dialog still live");
        }

        private static async Task VerifyQueueFeedbackAsync(PrinterSettingsViewModel vm)
        {
            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = new SingleFlightDiagnostic<PrinterQueueDiagnostic>();
            vm.ReadQueueAsync = name => reader.RunAsync(name, () =>
            {
                pending.Task.GetAwaiter().GetResult();
                return new PrinterQueueDiagnostic
                {
                    QueueName = name, DriverName = "QA_DRIVER", PortName = "USB001", Available = true,
                    Status = WindowsSpoolerPrinterInventory.PrinterStatusPaperOut, JobsAvailable = true, JobCount = 7
                };
            }, TimeSpan.FromSeconds(2));
            vm.PrinterName = "QA_A";
            var stale = vm.ReadQueueDiagnosticsAsync();
            await System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(() => { });
            Require(!stale.IsCompleted, "diagnostics blocked the dispatcher");
            vm.PrinterName = "QA_B";
            vm.PrinterName = "QA_A";
            pending.SetResult(true);
            await stale;
            Require(vm.DiagnosticDetails == "", "late result survived a selection change");
            await vm.ReadQueueDiagnosticsAsync();
            foreach (var token in new[] { "QA_A", "QA_DRIVER", "USB001", PosLocalization.T("printer.paperOut"), "7" })
                Require(vm.DiagnosticDetails.Contains(token), "queue detail missing " + token);
            var version = vm.SelectionVersion;
            vm.PrinterName = "QA_B";
            vm.RecordTestResult(version, "STALE_TEST");
            Require(vm.DiagnosticDetails == "" && !vm.TestPrintStatusMessage.Contains("STALE_TEST"), "stale queue feedback");
        }

        private static async Task CheckHardwareOutputAuthorizationAsync(PosWorkflowService service)
        {
            var safeStart = typeof(Win7POS.Wpf.App).GetProperty("IsSafeStart", BindingFlags.Static | BindingFlags.NonPublic);
            var setter = safeStart?.GetSetMethod(true);
            var receiptField = typeof(PosWorkflowService).GetField("_receiptPrinter", BindingFlags.Instance | BindingFlags.NonPublic);
            var discoveryField = typeof(PosWorkflowService).GetField("_printerDiscoveryTask", BindingFlags.Instance | BindingFlags.NonPublic);
            Require(setter != null && receiptField != null && discoveryField != null, "hardware authorization fixture hooks missing");
            var originalSafeStart = (bool)safeStart.GetValue(null);
            var originalPrinter = receiptField.GetValue(service);
            var printer = new FixtureReceiptPrinter();
            var receiptSettings = new PosPrinterSettings { ReceiptEnabled = true, PrinterName = "QA_AUTH_PHYSICAL" };
            var inventory = new[] { new InstalledPrinterInfo { Name = "QA_AUTH_PHYSICAL", OutputKind = PrinterOutputKind.Physical, IsInventoryFresh = true, IsAvailable = true } };
            try
            {
                // Every output is intercepted; pending inventory prevents native discovery.
                receiptField.SetValue(service, printer);
                setter.Invoke(null, new object[] { false });
                await RequireDeniedAsync(() => service.TestReceiptPrinterAsync(receiptSettings, "fixture", false));
                await RequireDeniedAsync(() => service.TestCashDrawerAsync("QA_AUTH_PHYSICAL", "27,112,0,25,250"));
                for (var drawer = 0; drawer < 2; drawer++)
                {
                    var pendingInventory = new TaskCompletionSource<IReadOnlyList<InstalledPrinterInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    discoveryField.SetValue(service, pendingInventory.Task);
                    var actor = 1;
                    var originalActor = actor;
                    var demands = 0;
                    Action demand = () => { demands++; if (actor != originalActor) throw new InvalidOperationException("fixture operator changed"); };
                    var output = drawer == 0
                        ? service.TestReceiptPrinterAsync(receiptSettings, "fixture", false, demand)
                        : service.TestCashDrawerAsync("QA_AUTH_PHYSICAL", "27,112,0,25,250", demand);
                    Require(demands == 1 && !output.IsCompleted, "hardware test did not await controlled discovery after initial authorization");
                    actor = 2;
                    pendingInventory.SetResult(inventory);
                    await RequireDeniedAsync(() => output);
                    Require(demands == 2 && printer.PrintCalls == 0 && printer.DrawerCalls == 0, "operator change during discovery reached hardware output");
                }
                // A held permission still allows one intercepted effect after discovery.
                var allowedInventory = new TaskCompletionSource<IReadOnlyList<InstalledPrinterInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
                discoveryField.SetValue(service, allowedInventory.Task);
                var allowed = service.TestReceiptPrinterAsync(receiptSettings, "fixture", false, () => { });
                allowedInventory.SetResult(inventory);
                await allowed;
                Require(printer.PrintCalls == 1 && printer.DrawerCalls == 0, "authorized hardware test lost its single effect");
                await VerifyQueueFailuresAsync(service, receiptSettings, printer);
                var delayed = new TaskCompletionSource<IReadOnlyList<InstalledPrinterInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
                discoveryField.SetValue(service, delayed.Task);
                try
                {
                    var timeout = await service.GetPrinterInventoryAsync();
                    Require(!timeout.Fresh && timeout.Queues.Any() && timeout.Queues.All(q => !q.IsInventoryFresh),
                        "inventory timeout returned an actionable queue");
                }
                finally { delayed.TrySetResult(inventory); }
                await VerifyDrawerChangesAsync(service, printer, discoveryField);
            }
            finally
            {
                receiptField.SetValue(service, originalPrinter);
                setter.Invoke(null, new object[] { originalSafeStart });
            }
        }

        private static async Task VerifyDrawerChangesAsync(PosWorkflowService service, FixtureReceiptPrinter printer, FieldInfo discoveryField)
        {
            using var pos = new PosViewModel(service, permissionService: new FixturePermissionService());
            var queue = new InstalledPrinterInfo { Name = "A", DriverName = "QA", IsInventoryFresh = true,
                IsAvailable = true, OutputKind = PrinterOutputKind.Physical };
            foreach (bool dispatched in new[] { false, true })
            foreach (var change in new[] { "preset", "custom", "command", "mode", "disabled", "AB", "ABA", "close", "operator" })
            {
                bool current = true;
                using var vm = new PrinterSettingsViewModel { CashDrawerEnabled = true, PrinterName = "A" };
                if (change == "ABA") vm.CashDrawerPrinterName = "A";
                vm.ConfigureLoading(_ => Task.FromResult("sample"), () => current);
                vm.ReplaceInstalledPrinters(new[] { queue });
                vm.TestCashDrawerRequested += (name, command) => pos.TestDrawerFromSettingsAsync(vm, name, command);
                vm.RequestClose += _ => vm.Dispose();
                var inventory = new TaskCompletionSource<IReadOnlyList<InstalledPrinterInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
                var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                discoveryField.SetValue(service, inventory.Task);
                int initial = printer.DrawerCalls;
                printer.PauseDrawer = () => { sent.TrySetResult(true); return release.Task; };
                try
                {
                    vm.TestCashDrawerCommand.Execute(null);
                    Require(!vm.ActiveTestOperation.IsCompleted && vm.CancelCommand.CanExecute(null), "pending drawer not cancellable");
                    if (dispatched)
                    {
                        inventory.SetResult(new[] { queue });
                        Require(await Task.WhenAny(sent.Task, vm.ActiveTestOperation) == sent.Task, "missing intercepted dispatch");
                    }
                    switch (change)
                    {
                        case "preset": vm.DrawerPreset = CashDrawerPreset.EscposPin5; break;
                        case "custom": vm.DrawerPreset = CashDrawerPreset.Custom; break;
                        case "command": vm.CashDrawerCommand = "27,112,1,25,250"; break;
                        case "mode": vm.CashDrawerMode = "disabled"; break;
                        case "disabled": vm.CashDrawerEnabled = false; break;
                        case "AB": vm.PrinterName = "B"; break;
                        case "ABA": vm.CashDrawerPrinterName = "B"; vm.CashDrawerPrinterName = "A"; break;
                        case "close": vm.CancelCommand.Execute(null); break;
                        case "operator": current = false; break;
                    }
                }
                finally
                {
                    inventory.TrySetResult(new[] { queue });
                    release.TrySetResult(true);
                    await vm.ActiveTestOperation;
                    printer.PauseDrawer = null;
                }
                Require(printer.DrawerCalls == initial + (dispatched ? 1 : 0) &&
                    !vm.ConfirmDrawerTestCommand.CanExecute(null) &&
                    !vm.DrawerHealth.Contains(PosLocalization.T("hardware.testFailed")), "stale drawer effect " + change);
            }
        }

        private static async Task VerifyQueueFailuresAsync(PosWorkflowService service, PosPrinterSettings settings, FixtureReceiptPrinter printer)
        {
            var map = typeof(WindowsPrinterDiscovery).GetMethod("CreateFromSpooler", BindingFlags.Static | BindingFlags.NonPublic);
            InstalledPrinterInfo Queue(string name, uint status = 0, string driver = "QA_DRIVER", string port = "USB001")
                => (InstalledPrinterInfo)map.Invoke(null, new object[] { new WindowsSpoolerPrinterInfo
                {
                    Name = name, Status = status, DriverName = driver, PortName = port, DetailsAvailable = true, HasDevMode = true
                }, "OTHER_DEFAULT" });
            settings.AllowWindowsDefault = true;
            var target = settings.PrinterName;
            var other = Queue("OTHER_DEFAULT");
            var good = Queue(target);
            var prior = service.DiscoverPrinters;
            try
            {
                foreach (var invalid in new[] { null, Queue(target, driver: ""), Queue(target, port: "FILE:"),
                    Queue(target, WindowsSpoolerPrinterInventory.PrinterStatusOffline),
                    Queue(target, WindowsSpoolerPrinterInventory.PrinterStatusPaused),
                    Queue(target, WindowsSpoolerPrinterInventory.PrinterStatusPaperOut) })
                {
                    service.DiscoverPrinters = () => new[] { other, invalid };
                    await RequireDeniedAsync(() => service.TestReceiptPrinterAsync(settings, "fixture", false, () => { }));
                }
                service.DiscoverPrinters = () => new[] { other, good };
                await service.GetInstalledPrintersAsync();
                service.DiscoverPrinters = () => throw new InvalidOperationException("QA spooler stopped");
                await RequireDeniedAsync(() => service.TestReceiptPrinterAsync(settings, "fixture", true, () => { }));
                Require(printer.PrintCalls == 1, "stale inventory, virtual queue or changed default received a job");
                service.DiscoverPrinters = () => new[] { other, good };
                var sample = await service.BuildPrinterTestReceiptAsync(true);
                await service.TestReceiptPrinterAsync(settings, sample, true, () => { });
                Require(printer.PrintCalls == 2 && printer.LastName == target && printer.LastText == sample &&
                    printer.DrawerCalls == 0, "explicit reconnect test changed destination or payload");
            }
            finally { service.DiscoverPrinters = prior; }
        }

        private static async Task RequireDeniedAsync(Func<Task> operation)
        {
            var denied = false;
            try { await operation(); }
            catch (InvalidOperationException) { denied = true; }
            Require(denied, "hardware output service accepted missing or revoked authorization");
        }

        private sealed class FixtureReceiptPrinter : IReceiptPrinter
        {
            public int PrintCalls { get; private set; }
            public int DrawerCalls { get; private set; }
            public string LastName, LastText;
            public Task PrintAsync(string text, ReceiptPrintOptions options)
            {
                LastName = options.PrinterName;
                LastText = text;
                PrintCalls++;
                return Task.CompletedTask;
            }
            public Func<Task> PauseDrawer;
            public Task OpenCashDrawerAsync(ReceiptPrintOptions options) { DrawerCalls++; return PauseDrawer?.Invoke() ?? Task.CompletedTask; }
        }

        private static void Require(bool value, string reason) => FunctionalCompletionSmoke.Require(value, reason);
        private sealed class FixturePermissionService : IPermissionService
        {
            public bool Has(string code) => true;
            public void Demand(string code, string operation) { }
            public bool CanOverride(string code) => false;
        }
    }
}

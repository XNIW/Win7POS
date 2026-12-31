using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Dapper;
using Win7POS.Core.Models;
using Win7POS.Core.Pos;
using Win7POS.Core.Security;
using Win7POS.Core.Hardware;
using Win7POS.Data;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Infrastructure.Security;
using Win7POS.Wpf.Infrastructure;
using Win7POS.Wpf.Pos;
using Win7POS.Wpf.Pos.Online;
using Win7POS.Wpf.Products;
using Win7POS.Wpf.Products.Images;

namespace Win7POS.Wpf.UiSmokeHarness
{
    internal static class CartPerformanceRegressionSmoke
    {
        private static void Require(bool condition, string reason,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0) =>
            FunctionalCompletionSmoke.Require(condition, reason, sourceFile, sourceLine);

        internal static async Task<IOperatorSession> CreateQaOperatorAsync()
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
            store.SaveFirstLogin(response, "qa-performance-" + Guid.NewGuid().ToString("N"));
            await AuthorizationLeaseWpfSmoke.SeedCatalogSaleSafetyAsync(factory);
            var username = await users.FindTrustedRemoteStaffUsernameAsync(response.Shop.ShopId, response.Shop.ShopCode,
                response.Staff.StaffId, response.Staff.StaffCode, response.Staff.CredentialVersion);
            var session = new OperatorSession(users, new SecurityRepository(factory), new PosOfflineAuthorizationLeaseGuard(store, () => DateTimeOffset.UtcNow));
            Require(await session.LoginAsync(username, "2468") == LoginResult.Success, "QA operator login failed");
            return session;
        }

        internal static async Task WaitAsync(Func<bool> condition, string reason, int milliseconds = 5000,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            var time = Stopwatch.StartNew();
            while (!condition() && time.ElapsedMilliseconds < milliseconds) await Task.Delay(5);
            Require(condition(), reason, sourceFile, sourceLine);
        }

        internal static async Task DrainAsync(string phase = "background", int iteration = 1, ProgressBar indicator = null,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
        {
            var observation = PerfPhaseDrainObservation.Claim();
            var dispatcher = Dispatcher.CurrentDispatcher;
            observation?.Enter(dispatcher);
            var observedOperation = dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            var probe = observedOperation.Task;
            var beforeDelay = Stopwatch.GetTimestamp();
            var delay = Task.Delay(3000);
            var afterDelay = Stopwatch.GetTimestamp();
            var winner = await Task.WhenAny(probe, delay);
            var beforeDecision = Stopwatch.GetTimestamp();
            var decision = observedOperation.Status;
            var afterDecision = Stopwatch.GetTimestamp();
            observation?.Resumed(winner, probe, delay, decision, beforeDelay, afterDelay, beforeDecision, afterDecision);
            if (decision != DispatcherOperationStatus.Completed)
            {
                var aborted = observedOperation.Abort();
                observation?.AbortReturned(aborted, Stopwatch.GetTimestamp());
                // Capture private context only once the decision and abort are over. The public
                // event carries only the typed caller ID, never the path, phase or exception text.
                var progress = indicator == null ? "" : indicator.Dispatcher.CheckAccess()
                    ? $" loaded={indicator.IsLoaded} visible={indicator.IsVisible} indeterminate={indicator.IsIndeterminate}"
                    : " indicator=other_dispatcher";
                var detail = $"phase={phase} iteration={iteration} start={beforeDelay} decision={beforeDecision} frequency={Stopwatch.Frequency}" +
                    $" winner={(winner == probe ? "probe" : "delay")} beforeAbort={decision} aborted={aborted}{progress}";
                throw new TypedQaDiagnosticWriter.LocatedFailure("Background did not progress", sourceFile, sourceLine, detail);
            }
        }

        internal static System.Collections.Generic.IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            yield return root;
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
                foreach (var item in Descendants(VisualTreeHelper.GetChild(root, index))) yield return item;
        }

        internal static async Task RunAsync()
        {
            CartPerformanceDiagnostics.OperationObserver.VerifyConcurrentShutdown(Dispatcher.CurrentDispatcher);
            var previous = OperatorSessionHolder.Current;
            Window host = null;
            PosViewModel vm = null;
            HardwareSettingsRepository scannerHardware = null;
            HardwareSettings priorHardware = null;
            var phase = "initialization";
            try
            {
                OperatorSessionHolder.Current = await CreateQaOperatorAsync();
                using (var connection = new SqliteConnectionFactory(PosDbOptions.Default()).Open())
                    connection.Execute(@"WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<500)
INSERT INTO products(barcode,name,unitPrice,is_active) SELECT printf('PERF%04d',x),'中文 café long wrapped product '||x,1000,1 FROM n;
INSERT INTO product_meta(barcode,stock_qty) SELECT barcode,10000 FROM products WHERE barcode LIKE 'PERF%';");
                scannerHardware = new HardwareSettingsRepository(new SettingsRepository(new SqliteConnectionFactory(PosDbOptions.Default())));
                priorHardware = await scannerHardware.LoadAsync();
                var scannerFixture = priorHardware.Copy();
                scannerFixture.Scanner = new ScannerInputSettings { Terminator = ScannerTerminator.EnterOrTab };
                await scannerHardware.SaveAsync(scannerFixture, "qa_fixture", () => { });
                var view = new PosView(); // Preserve constructor composition and events.
                vm = (PosViewModel)view.DataContext;
                var loaded = false;
                view.Loaded += (_, __) => loaded = true;
                host = new Window { Content = view, Width = 1024, Height = 768, ShowInTaskbar = false };
                host.Show();
                await WaitAsync(() => loaded && !vm.IsBusy, "real view initialization");
                var overlay = (Border)view.FindName("BusyOverlay");
                Require(overlay.Visibility == Visibility.Collapsed, "idle cart must leave input available");
                vm.IsBusy = true;
                Require(overlay.Visibility == Visibility.Visible && overlay.IsHitTestVisible && overlay.Background != null,
                    "busy cart must continue to shield pointer input");
                Require(overlay.Child is TextBlock message && !string.IsNullOrWhiteSpace(message.Text),
                    "busy cart must show a static loading message");
                vm.IsBusy = false;
                Require(overlay.Visibility == Visibility.Collapsed, "busy shield must clear on completion");
                phase = "cart mode persistence dispatcher progress";
                await VerifyCartModePersistenceAsync(vm);
                phase = "child environment failure is terminal";
                var environmentDirectory = Path.Combine(Path.GetDirectoryName(PosDbOptions.Default().DbPath), "environment-gate-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(environmentDirectory);
                using (var environment = new PerformanceEnvironment(environmentDirectory))
                {
                    var hidden = new Window(); // Never hide or alter the active QA desktop/window.
                    try
                    {
                        foreach (var sampleHost in new[] { hidden, host })
                        {
                            var rejected = false;
                            try { environment.SampleOrThrow(sampleHost); }
                            catch (InvalidOperationException error) when (error.Message == "qualification_environment_invalid") { rejected = true; }
                            Require(rejected && !environment.Valid, "invalid environment resumed qualification");
                        }
                        // Read before Dispose: the decisive invalid sample must already be flushed.
                        string[] samples;
                        using (var reader = new StreamReader(new FileStream(Path.Combine(environmentDirectory, "qualification-environment.csv"),
                            FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                            samples = reader.ReadToEnd().Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
                        Require(samples.Length == 3 && samples[1].Split(',')[5] == "0", "invalid child sample was not preserved immediately");
                    }
                    finally { hidden.Close(); }
                }
                phase = "public input queue accounting";
                var accountingStart = Stopwatch.GetTimestamp();
                long callbackStart = 0, callbackEnd = 0;
                _ = Dispatcher.CurrentDispatcher.BeginInvoke((Action)(() =>
                {
                    callbackStart = Stopwatch.GetTimestamp();
                    System.Threading.Thread.Sleep(40);
                    callbackEnd = Stopwatch.GetTimestamp();
                }), DispatcherPriority.Normal);
                long accountingReturn = 0;
                object deliveredPriority = null;
                var delivered = CartQualificationSmoke.QueuePublicInput(() =>
                {
                    accountingReturn = Stopwatch.GetTimestamp();
                    var context = System.Threading.SynchronizationContext.Current;
                    deliveredPriority = context.GetType().GetField("_priority", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(context);
                });
                await delivered.Task;
                var accountedOverhead = CartQualificationSmoke.CommandOverheadMs(accountingStart, accountingReturn, 0, 0, 0);
                var callbackMilliseconds = (callbackEnd - callbackStart) * 1000d / Stopwatch.Frequency;
                Require(deliveredPriority is DispatcherPriority priority && priority == DispatcherPriority.Input &&
                    callbackStart >= accountingStart && callbackEnd > callbackStart && accountingReturn >= callbackEnd && accountedOverhead >= callbackMilliseconds,
                    "public input enqueue/intervening dispatcher work escaped measurement: " + accountedOverhead);
                phase = "initial visual progress";
                await DrainAsync(phase);
                var barcode = (TextBox)view.FindName("BarcodeBox");
                var rows = (ListBox)view.FindName("CartListBox");
                var grid = (ListBox)view.FindName("CartGridListBox");
                // Execute through the public input event, command and real VM.
                for (var index = 1; index <= 50; index++)
                {
                    phase = "public scan " + index;
                    barcode.Text = "PERF" + index.ToString("D4");
                    barcode.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                    barcode.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(barcode), Environment.TickCount, Key.Enter)
                    { RoutedEvent = Keyboard.KeyDownEvent });
                    var expected = index;
                    // IsBusy/count can be published before AsyncRelayCommand's
                    // completion continuation re-enables the public command.
                    // One existing 5-second wait covers state AND readiness.
                    await WaitAsync(() => !vm.IsBusy && vm.CartItems.Count == expected && vm.AddBarcodeCommand.CanExecute(null), "public scanner command lost input");
                }
                phase = "routed scanner input and composition";
                Require(vm.AcceptsScannerTerminator(ScannerTerminator.Enter) && vm.AcceptsScannerTerminator(ScannerTerminator.Tab), "scanner fixture not applied");
                var inputRow = vm.CartItems.Single(row => row.Barcode == "PERF0050");
                var routedIteration = 0;
                async Task RoutedScanAsync(Key key, bool preview, bool accepted)
                {
                    phase = "routed scanner focus";
                    view.RestoreScannerFocus(); await DrainAsync(phase, ++routedIteration);
                    Require(barcode.IsKeyboardFocused, "routed scanner needs actual barcode focus");
                    barcode.Text = "PERF0050";
                    barcode.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                    var expectedQuantity = inputRow.Quantity + (accepted ? 1 : 0);
                    await CartQualificationSmoke.QueuePublicInput(() =>
                    {
                        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(barcode), Environment.TickCount, key)
                            { RoutedEvent = preview ? Keyboard.PreviewKeyDownEvent : Keyboard.KeyDownEvent };
                        barcode.RaiseEvent(args);
                        if (preview) { args.RoutedEvent = Keyboard.KeyDownEvent; barcode.RaiseEvent(args); }
                    }).Task;
                    if (accepted) await WaitAsync(() => !vm.IsBusy && inputRow.Quantity == expectedQuantity, "routed scanner lost input");
                    phase = "routed scanner result";
                    await DrainAsync(phase, routedIteration);
                    Require(!vm.IsBusy && inputRow.Quantity == expectedQuantity && barcode.IsKeyboardFocused, "routed scanner duplicated input or lost focus");
                    Require(accepted ? vm.BarcodeInput == "" && ReferenceEquals(vm.SelectedCartItem, inputRow) : vm.BarcodeInput == "PERF0050",
                        "routed scanner input/selection changed unexpectedly");
                }
                await RoutedScanAsync(Key.Enter, true, true);
                await RoutedScanAsync(Key.Enter, false, true); // Existing KeyDown surface.
                await RoutedScanAsync(Key.Tab, true, true);
                var barcodeComposition = new TextComposition(InputManager.Current, barcode, "PERF0050", TextCompositionAutoComplete.Off);
                TextCompositionManager.StartComposition(barcodeComposition);
                await RoutedScanAsync(Key.Enter, true, false);
                TextCompositionManager.CompleteComposition(barcodeComposition);
                await RoutedScanAsync(Key.Enter, true, true);
                var tabOnly = scannerFixture.Copy(); tabOnly.Scanner.Terminator = ScannerTerminator.Tab;
                await scannerHardware.SaveAsync(tabOnly, "qa_fixture", () => { });
                await WaitAsync(() => vm.AcceptsScannerTerminator(ScannerTerminator.Tab) && !vm.AcceptsScannerTerminator(ScannerTerminator.Enter), "Tab-only scanner profile not applied");
                await RoutedScanAsync(Key.Enter, true, false);
                await RoutedScanAsync(Key.Tab, true, true);
                await scannerHardware.SaveAsync(scannerFixture, "qa_fixture", () => { });
                await WaitAsync(() => vm.AcceptsScannerTerminator(ScannerTerminator.Enter) && vm.AcceptsScannerTerminator(ScannerTerminator.Tab), "scanner fixture not restored");
                var first = vm.CartItems[0];
                for (var repeat = 0; repeat < 20; repeat++)
                {
                    vm.BarcodeInput = "PERF0001";
                    Require(vm.AddBarcodeCommand.CanExecute(null), "scan command unexpectedly disabled");
                    vm.AddBarcodeCommand.Execute(null);
                    var quantity = repeat + 2;
                    await WaitAsync(() => !vm.IsBusy && first.Quantity == quantity, "repeated public scan lost quantity");
                }
                Require(ReferenceEquals(first, vm.CartItems[0]) && ReferenceEquals(vm.SelectedCartItem, first), "scan changed row identity or selection");
                // Fixture expansion is separate from the public-command checks.
                var service = (PosWorkflowService)typeof(PosViewModel).GetField("_service", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(vm);
                var session = (PosSession)typeof(PosWorkflowService).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(service);
                session.ReplaceWithLines(Enumerable.Range(1, 500).Select(index => new RestoredLine
                { Barcode = "PERF" + index.ToString("D4"), Name = index % 3 == 0 ? "短" : "中文 café wrapped product " + index, UnitPrice = 1000, Quantity = 1 }).ToList());
                vm.ApplyDiscountSnapshot(await service.GetSnapshotAsync());
                phase = "qualification fixture readiness";
                await CartQualificationSmoke.PrepareFixtureAsync(view, vm, rows);
                Require(rows.Items.Count == 500 && rows.IsMeasureValid && rows.IsArrangeValid &&
                    Descendants(rows).OfType<ListBoxItem>().Any(), "qualification fixture started without rendered rows");
                var measuredCardHeights = new System.Collections.Generic.HashSet<double>();
                var modeIteration = 0;
                var scrollIteration = 0;
                foreach (var width in new[] { 1024d, 1440d, 800d, 1024d })
                {
                    host.Width = width;
                    foreach (var mode in new[] { CartViewMode.Grid, CartViewMode.Rows, CartViewMode.Grid })
                    {
                        await vm.SetCartViewModeAsync(mode);
                        view.UpdateLayout();
                        phase = "mode " + mode + " width=" + width;
                        await DrainAsync(phase, ++modeIteration);
                        var active = mode == CartViewMode.Grid ? grid : rows;
                        foreach (var index in new[] { 499, 0, 250, 499 })
                        {
                            phase = "scroll " + mode + " width=" + width + " index=" + index;
                            vm.SelectedCartItem = vm.CartItems[index];
                            active.ScrollIntoView(active.SelectedItem);
                            view.UpdateLayout();
                            await DrainAsync(phase, ++scrollIteration);
                            view.UpdateLayout();
                            var container = active.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement;
                            Require(container != null, "selected item was not realized");
                            Require(active.IsAncestorOf(container), "detached selected container; mode=" + vm.CartViewMode + ";visibility=" + active.Visibility + ";size=" + active.RenderSize + ";parent=" + VisualTreeHelper.GetParent(container)?.GetType().FullName +
                                "; visual indices=" + string.Join(",", Descendants(active).OfType<ListBoxItem>().Select(item => active.ItemContainerGenerator.IndexFromContainer(item))));
                            var bounds = container.TransformToAncestor(active).TransformBounds(new Rect(container.RenderSize));
                            Require(bounds.Bottom > 0 && bounds.Top < active.ActualHeight, "selected item outside viewport");
                            var realized = Enumerable.Range(0, 500).Select(i => active.ItemContainerGenerator.ContainerFromIndex(i)).OfType<FrameworkElement>().ToArray();
                            Require(realized.Length < 80, "cart realized all containers");
                            if (mode == CartViewMode.Grid)
                            {
                                Require(Descendants(active).OfType<VirtualizingCartWrapPanel>().Any(), "grid panel contract missing");
                                if (active.ActualWidth >= 368) Require(realized.Select(item => Math.Round(item.TransformToAncestor(active).Transform(new Point()).X)).Distinct().Count() > 1, "grid lost multiple columns");
                                Require(realized.All(item => item.ActualHeight > 0 && item.DesiredSize.Height <= item.ActualHeight + item.Margin.Top + item.Margin.Bottom + 1), "card height clipped");
                                foreach (var item in realized) measuredCardHeights.Add(Math.Round(item.DesiredSize.Height));
                            }
                        }
                    }
                }
                Require(measuredCardHeights.Count > 1, "variable-height card fixture did not exercise different heights");
                phase = "public quantity after recycling";
                var recycledRow = vm.CartItems[250];
                var recycledQuantity = recycledRow.Quantity + 1;
                vm.BarcodeInput = recycledRow.Barcode;
                vm.AddBarcodeCommand.Execute(null);
                await WaitAsync(() => !vm.IsBusy && recycledRow.Quantity == recycledQuantity, "public scan after recycling lost quantity");
                await DrainAsync(phase); view.UpdateLayout();
                Require(ReferenceEquals(vm.CartItems[250], recycledRow) && ReferenceEquals(vm.SelectedCartItem, recycledRow), "scan after recycling changed identity or selection");
                phase = "image binding after container recycling";
                await vm.SetCartViewModeAsync(CartViewMode.Grid);
                await WaitAsync(() => vm.CartItems.All(row => row.ProductImage != null), "cart image metadata did not settle");
                var previousCards = new System.Collections.Generic.Dictionary<ListBoxItem, string>();
                var recycledImages = 0;
                var imageIteration = 0;
                foreach (var index in new[] { 0, 499, 250, 0 })
                {
                    vm.SelectedCartItem = vm.CartItems[index];
                    grid.ScrollIntoView(grid.SelectedItem);
                    view.UpdateLayout(); await DrainAsync(phase, ++imageIteration); view.UpdateLayout();
                    foreach (var item in Descendants(grid).OfType<ListBoxItem>())
                    {
                        var rowIndex = grid.ItemContainerGenerator.IndexFromContainer(item);
                        Require(rowIndex >= 0, "recycled image card lost item mapping");
                        var row = vm.CartItems[rowIndex];
                        var presenter = Descendants(item).OfType<ProductImageListPresenter>().Single();
                        Require(ReferenceEquals(presenter.Product, row.ProductImage) && presenter.Product.Barcode == row.Barcode,
                            "recycled image presenter retained another product");
                        var display = (ProductImageDisplayViewModel)Descendants(presenter).OfType<ProductImagePresenter>().Single().DataContext;
                        if (previousCards.TryGetValue(item, out var oldBarcode) && oldBarcode != row.Barcode)
                        {
                            await WaitAsync(() => display.ShowsPlaceholder && display.Image == null, "recycled card retained the previous product image");
                            recycledImages++;
                        }
                        // Seed a distinctive visible image through the real presentation
                        // API. The next product has no image and must clear this source.
                        display.SetLoaded(new DrawingImage(new GeometryDrawing(Brushes.Magenta, null, new RectangleGeometry(new Rect(0, 0, 16, 16)))));
                        previousCards[item] = row.Barcode;
                    }
                }
                Require(recycledImages > 0, "image regression did not exercise container reuse");
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(PosDbOptions.Default().DbPath), "cart-image-recycling.txt"),
                    "PASS reused_cards=" + recycledImages + ";product_binding=true;previous_image_cleared=true;synthetic_presenter_image=true");
                previousCards.Clear();
                phase = "grid structural changes and last public scan";
                await vm.SetCartViewModeAsync(CartViewMode.Grid);
                vm.SelectedCartItem = vm.CartItems[499];
                vm.RemoveLineCommand.Execute(null);
                await WaitAsync(() => !vm.IsBusy && vm.CartItems.Count == 499, "public removal failed");
                vm.BarcodeInput = "PERF0500";
                vm.AddBarcodeCommand.Execute(null);
                await WaitAsync(() => !vm.IsBusy && vm.CartItems.Count == 500, "last public product scan failed");
                await DrainAsync(phase); view.UpdateLayout();
                Require(vm.SelectedCartItem.Barcode == "PERF0500" && grid.IsAncestorOf((DependencyObject)grid.ItemContainerGenerator.ContainerFromItem(vm.SelectedCartItem)), "last added card detached");
                session.ReplaceWithLines(new RestoredLine[0]);
                vm.ApplyDiscountSnapshot(await service.GetSnapshotAsync());
                await DrainAsync(phase); view.UpdateLayout();
                Require(grid.Items.Count == 0 && !Descendants(grid).OfType<ListBoxItem>().Any(), "empty grid retained cards");
                vm.BarcodeInput = "PERF0500";
                vm.AddBarcodeCommand.Execute(null);
                await WaitAsync(() => !vm.IsBusy && vm.CartItems.Count == 1, "scan after clearing failed");
                await DrainAsync(phase); view.UpdateLayout();
                Require(grid.IsAncestorOf((DependencyObject)grid.ItemContainerGenerator.ContainerFromIndex(0)), "new card after empty grid detached");
                phase = "small focus rectangle in tall card";
                host.Height = 360; view.UpdateLayout(); await DrainAsync(phase);
                var panel = Descendants(grid).OfType<VirtualizingCartWrapPanel>().Single();
                var card = (FrameworkElement)grid.ItemContainerGenerator.ContainerFromIndex(0);
                Require(panel.ViewportHeight > 0 && panel.ViewportHeight < card.ActualHeight, "short viewport fixture missing");
                panel.SetVerticalOffset(0); view.UpdateLayout();
                panel.MakeVisible(card, new Rect(0, 0, 50, 20));
                Require(panel.VerticalOffset == 0, "bringing card top into view scrolled it away");
                host.Height = 768; view.UpdateLayout(); await DrainAsync(phase);
                // Actual template indicators must stop while hidden and restart
                // when visible/loading, including an ancestor becoming collapsed.
                var imageModel = new ProductImageDisplayViewModel();
                phase = "indicator lifetime";
                var image = new ProductImagePresenter { DataContext = imageModel };
                var imageHost = new Window { Content = image, Width = 200, Height = 160, Owner = host, ShowInTaskbar = false };
                try
                {
                    imageHost.Show(); imageModel.SetLoading(); imageHost.UpdateLayout(); await DrainAsync(phase);
                    var progress = Descendants(image).OfType<ProgressBar>().Single();
                    Require(progress.IsVisible && progress.IsIndeterminate, "visible loading indicator stopped");
                    image.Visibility = Visibility.Collapsed; imageHost.UpdateLayout(); await DrainAsync(phase);
                    Require(!progress.IsIndeterminate, "hidden loading indicator animates");
                    image.Visibility = Visibility.Visible; imageModel.SetNoImage(); imageHost.UpdateLayout(); await DrainAsync(phase);
                    Require(!progress.IsIndeterminate, "completed image indicator animates");
                }
                finally { imageHost.Close(); }
                phase = "image editor idle";
                var editorModel = new ProductEditViewModel(ProductEditMode.Edit,
                    new ProductDetailsRow { Id = 1, Barcode = "P00000001", Name = "Synthetic indicator lifecycle", UnitPrice = 1 },
                    ProductsWorkflowService.CreateDefault());
                var editorHost = new ProductEditDialog(editorModel) { Owner = DialogOwnerHelper.GetSafeOwner() };
                var editorProgress = (ProgressBar)editorHost.FindName("ImageUploadProgress");
                try
                {
                    editorHost.Show(); editorHost.UpdateLayout(); await DrainAsync("image editor idle", indicator: editorProgress);
                    Require(!editorProgress.IsVisible && !editorProgress.IsIndeterminate, "idle image editor keeps animating");
                    // Exercise the actual control/template's public visibility
                    // lifecycle without starting an upload or changing VM internals.
                    editorProgress.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Visible);
                    editorHost.UpdateLayout(); await DrainAsync("image editor active", indicator: editorProgress);
                    Require(editorProgress.IsVisible && editorProgress.IsIndeterminate, "visible image progress did not start");
                    var parent = (FrameworkElement)editorProgress.Parent;
                    parent.Visibility = Visibility.Collapsed; await DrainAsync("image editor ancestor hidden", indicator: editorProgress);
                    Require(!editorProgress.IsIndeterminate, "hidden image editor ancestor keeps animating");
                    parent.Visibility = Visibility.Visible; editorHost.UpdateLayout();
                    using (PerfPhaseDrainObservation.Arm(editorHost)) { await DrainAsync("image editor ancestor visible", indicator: editorProgress); }
                    Require(editorProgress.IsIndeterminate, "image progress did not restart");
                    editorProgress.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Collapsed); await DrainAsync("image editor completed", indicator: editorProgress);
                    Require(!editorProgress.IsIndeterminate, "completed image progress keeps animating");
                    editorProgress.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Visible); await DrainAsync("image editor restarted", indicator: editorProgress);
                    editorHost.Close(); await DrainAsync("image editor closed", indicator: editorProgress);
                    Require(!editorProgress.IsIndeterminate, "closed image editor keeps animating");
                }
                finally { editorHost.Close(); }
                phase = "reactivate cart";
                host.Activate(); await DrainAsync(phase);
                phase = "bounded observer synchronous completion ordering";
                var dispatcher = Dispatcher.CurrentDispatcher;
                BoundedDispatcherObservation.VerifyControlledEvents(dispatcher);
                using (var observer = new BoundedDispatcherObservation(dispatcher))
                {
                    await Task.Run(() =>
                    {
                        for (var index = 0; index < 6000; index++) dispatcher.Invoke(() => { }, DispatcherPriority.Send);
                    });
                    var observation = observer.Snapshot();
                    Require(observer.Dropped == 0 && observation.Pending < 32, "completed synchronous operations saturated observer: " + observer.OverflowDetail);
                }
                // Equivalent visual requests must be bounded; scans above are
                // deliberately not coalesced or discarded.
                var focusPosted = 0;
                phase = "focus requests";
                DispatcherHookEventHandler posted = (_, args) =>
                {
                    var callback = typeof(DispatcherOperation).GetField("_method", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(args.Operation) as Delegate;
                    if (callback?.Method.Name.IndexOf("FocusBarcode", StringComparison.Ordinal) >= 0) focusPosted++;
                };
                Dispatcher.CurrentDispatcher.Hooks.OperationPosted += posted;
                try { for (var i = 0; i < 250; i++) view.RestoreScannerFocus(); }
                finally { Dispatcher.CurrentDispatcher.Hooks.OperationPosted -= posted; }
                Require(focusPosted <= 1, "focus requests not coalesced: " + focusPosted);
                await DrainAsync(phase);
                Require(barcode.IsKeyboardFocusWithin, "scanner focus missing; hostActive=" + host.IsActive + "; hostVisible=" + host.IsVisible + "; viewLoaded=" + view.IsLoaded);
                var editorText = new TextBox();
                var editor = new Window { Content = editorText, Width = 300, Height = 150, Owner = host, ShowInTaskbar = false };
                try
                {
                    editor.Show(); editorText.Focus();
                    phase = "editor focus";
                    view.RestoreScannerFocus(); await DrainAsync(phase);
                    Require(editorText.IsKeyboardFocusWithin, "scanner stole focus from an active editor");
                    var composition = new TextComposition(InputManager.Current, editorText, "中文 café áéí", TextCompositionAutoComplete.Off);
                    TextCompositionManager.StartComposition(composition);
                    TextCompositionManager.CompleteComposition(composition);
                    Require(editorText.Text.Contains("中文 café áéí"), "Unicode composition lost text");
                }
                finally { editor.Close(); }
                phase = "closed cart focus";
                view.RestoreScannerFocus(); host.Close(); await DrainAsync(phase);
                Require(!barcode.IsKeyboardFocusWithin, "closed view retained keyboard focus");
            }
            catch (Exception error)
            {
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(PosDbOptions.Default().DbPath), "cart-regression-error.txt"), phase + Environment.NewLine + error);
                throw;
            }
            finally
            {
                host?.Close(); vm?.Dispose(); OperatorSessionHolder.Current = previous;
                if (scannerHardware != null && priorHardware != null) await scannerHardware.SaveAsync(priorHardware, "qa_fixture", () => { });
            }
        }

        private static async Task VerifyCartModePersistenceAsync(PosViewModel vm)
        {
            var service = (PosWorkflowService)typeof(PosViewModel).GetField("_service", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(vm);
            var factory = new SqliteConnectionFactory(PosDbOptions.Default());
            await vm.SetCartViewModeAsync(CartViewMode.Rows);
            await DrainAsync("cart mode before writer");
            var dispatcher = Dispatcher.CurrentDispatcher;
            var callerThread = Thread.CurrentThread.ManagedThreadId;
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var beginHold = new ManualResetEventSlim();
            using var releaseEarly = new ManualResetEventSlim();
            using var observer = new BoundedDispatcherObservation(dispatcher);
            long releasedTick = 0;
            var writerThread = 0;
            var writer = Task.Run(() =>
            {
                try
                {
                    writerThread = Thread.CurrentThread.ManagedThreadId;
                    using var connection = factory.Open();
                    using var transaction = connection.BeginTransaction();
                    ready.TrySetResult(true);
                    if (!beginHold.Wait(5000)) throw new TimeoutException("cart mode diagnostic was not armed");
                    // The owned writer, never the dispatcher, releases the lock.
                    // This is a causal contention fixture, not a performance budget.
                    releaseEarly.Wait(750);
                    transaction.Rollback();
                    Interlocked.Exchange(ref releasedTick, Stopwatch.GetTimestamp());
                }
                catch (Exception error) { ready.TrySetException(error); throw; }
            });
            try
            {
                Require(await Task.WhenAny(ready.Task, Task.Delay(5000)) == ready.Task, "cart mode writer did not acquire lock");
                await ready.Task;
                long markerTick = 0;
                var markerThread = 0;
                var marker = dispatcher.InvokeAsync(() =>
                {
                    markerThread = Thread.CurrentThread.ManagedThreadId;
                    markerTick = Stopwatch.GetTimestamp();
                }, DispatcherPriority.Input);
                var started = Stopwatch.GetTimestamp();
                beginHold.Set();
                var save = vm.SetCartViewModeAsync(CartViewMode.Grid);
                var returned = Stopwatch.GetTimestamp();
                var saves = new[] { save, vm.SetCartViewModeAsync(CartViewMode.Rows),
                    vm.SetCartViewModeAsync(CartViewMode.Grid), vm.SetCartViewModeAsync(CartViewMode.Rows) };
                await marker.Task;
                // A settings writer must not occupy the independent cart workflow gate.
                vm.BarcodeInput = "PERF0001";
                Require(vm.AddBarcodeCommand.CanExecute(null), "cart mode write disabled scanner");
                vm.AddBarcodeCommand.Execute(null);
                await WaitAsync(() => !vm.IsBusy && vm.CartItems.Count == 1 && vm.CartItems[0].Quantity == 1,
                    "scanner did not progress during cart mode persistence");
                var cartCompletedTick = Stopwatch.GetTimestamp();
                await Task.WhenAll(saves);
                await writer;
                await DrainAsync("cart mode after writer");
                var state = observer.Snapshot();
                var progressed = markerTick < Interlocked.Read(ref releasedTick);
                var cartProgressed = cartCompletedTick < Interlocked.Read(ref releasedTick);
                var persisted = await service.GetCartViewModeAsync();
                var line = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "CART_MODE_PERSISTENCE caller_thread={0}; writer_thread={1}; marker_thread={2}; call_return_ms={3:F3}; marker_ms={4:F3}; writer_release_ms={5:F3}; marker_before_release={6}; scroll_maximum_wait_ms={7:F3}; cart_before_release={8}; persisted={9}",
                    callerThread, writerThread, markerThread, (returned - started) * 1000d / Stopwatch.Frequency,
                    (markerTick - started) * 1000d / Stopwatch.Frequency,
                    (Interlocked.Read(ref releasedTick) - started) * 1000d / Stopwatch.Frequency,
                    progressed, state.ScrollMaximumWaitMs, cartProgressed, persisted);
                Console.WriteLine(line);
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(PosDbOptions.Default().DbPath), "cart-mode-persistence.txt"), line);
                Require(writerThread != callerThread && markerThread == callerThread, "cart mode diagnostic thread ownership mismatch");
                Require(progressed, "cart mode persistence blocked the dispatcher until SQLite writer release");
                Require(cartProgressed, "cart mode writer held the independent cart workflow gate");
                Require(persisted == "rows" && vm.CartViewMode == CartViewMode.Rows, "earlier cart mode write overwrote the last choice");

                var row = vm.CartItems[0];
                using (var connection = factory.Open())
                    connection.Execute($@"CREATE TRIGGER qa_cart_mode_write_failure BEFORE UPDATE ON app_settings
WHEN NEW.key = '{AppSettingKeys.PosCartViewMode}' AND NEW.value = 'grid'
BEGIN SELECT RAISE(ABORT, 'synthetic_cart_mode_write_failure'); END;");
                try
                {
                    var failed = vm.SetCartViewModeAsync(CartViewMode.Grid);
                    var latest = vm.SetCartViewModeAsync(CartViewMode.Rows);
                    await Task.WhenAll(failed, latest);
                    Require(vm.StatusMessage == Win7POS.Wpf.Localization.PosLocalization.Current.Text("settings.cartView.saveError"),
                        "cart mode write error was not reported");
                    Require(await service.GetCartViewModeAsync() == "rows" && vm.CartViewMode == CartViewMode.Rows,
                        "cart mode failure stranded the next write");
                    Require(vm.CartItems.Count == 1 && ReferenceEquals(vm.CartItems[0], row) && row.Quantity == 1,
                        "cart mode persistence failure changed the cart");
                    Console.WriteLine("CART_MODE_PERSISTENCE recovery=PASS; latest_choice=rows; cart_identity_preserved=True; quantity=1");
                }
                finally
                {
                    using var connection = factory.Open();
                    connection.Execute("DROP TRIGGER qa_cart_mode_write_failure;");
                }
            }
            finally
            {
                beginHold.Set(); releaseEarly.Set();
                await writer;
                await vm.SetCartViewModeAsync(CartViewMode.Rows);
                vm.ApplyDiscountSnapshot(await service.ClearCartAsync());
            }
        }
    }
}

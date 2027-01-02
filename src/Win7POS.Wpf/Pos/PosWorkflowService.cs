using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using Win7POS.Core;
using Win7POS.Core.Audit;
using Win7POS.Core.Hardware;
using Win7POS.Core.Models;
using Win7POS.Core.Online;
using Win7POS.Core.Pos;
using Win7POS.Core.Receipt;
using Win7POS.Core.Security;
using Win7POS.Core.Util;
using Win7POS.Data;
using Win7POS.Data.Adapters;
using Win7POS.Data.Backup;
using Win7POS.Data.Online;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Infrastructure;
using Win7POS.Wpf.Infrastructure.Security;
using Win7POS.Wpf.Localization;
using Win7POS.Wpf.Pos.Online;
using Win7POS.Wpf.Printing;

namespace Win7POS.Wpf.Pos
{
    public sealed class DbRestoreResult
    {
        public string ForeignKeyCheck { get; set; }
        public string IntegrityCheck { get; set; }
        public bool IntegrityOk { get; set; }
        public string PreRestoreBackupPath { get; set; }
        public string RestoredFromPath { get; set; }
        public bool SyncReviewRequired { get; set; }
    }

    public sealed partial class PosWorkflowService : IHeldCartWorkflow
    {
        private readonly bool _schemaAlreadyInitialized;
        private const string KeyPrinterName = AppSettingKeys.PosPrinterReceiptName;
        private const string KeyPrinterCopies = AppSettingKeys.PosPrinterReceiptCopies;
        private const string KeyAutoPrint = AppSettingKeys.PosPrinterReceiptAutoPrintAfterSale;
        private const string KeyReceiptEnabled = AppSettingKeys.PosPrinterReceiptEnabled;
        private const string KeyAllowWindowsDefault = AppSettingKeys.PosPrinterReceiptAllowWindowsDefault;
        private const string KeyAllowVirtualPrinters = AppSettingKeys.PosPrinterReceiptAllowVirtualPrinters;
        private const string KeyCashDrawerCommand = AppSettingKeys.PosCashDrawerCommand;
        private const string KeyCashDrawerEnabled = AppSettingKeys.PosCashDrawerEnabled;
        private const string KeyCashDrawerMode = AppSettingKeys.PosCashDrawerMode;
        private const string KeyCashDrawerPrinterName = AppSettingKeys.PosCashDrawerPrinterName;
        private const string KeyCashDrawerOpenOnCashSale = AppSettingKeys.PosCashDrawerOpenOnCashSale;
        private const string LegacyKeyPrinterName = "printer.name";
        private const string LegacyKeyPrinterCopies = "printer.copies";
        private const string LegacyKeyAutoPrint = "pos.autoPrint";
        private const string LegacyKeyCashDrawerCommand = "printer.cashDrawerCommand";
        private const string DefaultCashDrawerCommand = "27,112,0,25,250";
        private const string CashDrawerModeDisabled = "disabled";
        private const string CashDrawerModePrinterKick = "printer_kick";
        private const string KeyShopName = "shop.name";
        private const string KeyShopAddress = "shop.address";
        private const string KeyShopCity = "shop.city";
        private const string KeyShopRut = "shop.rut";
        private const string KeyShopPhone = "shop.phone";
        private const string KeyShopFooter = "shop.footer";
        private const string KeyFiscalBoletaNumber = "fiscal.boletaNumber";
        private const string KeyRestoreNeedsSyncReview = "pos.restore.needs_sync_review";
        private const string KeyRestoreLastCompletedAt = "pos.restore.last_completed_at";
        private const string KeyRestoreLastPreBackupPath = "pos.restore.last_pre_backup_path";
        private const string KeyRestoreLastSourcePath = "pos.restore.last_source_path";
        private const string KeyRestoreLastIntegrityCheck = "pos.restore.last_integrity_check";

        private readonly FileLogger _logger = new FileLogger("PosWorkflowService");
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _cartViewModeWriteGate = new SemaphoreSlim(1, 1);
        private readonly object _printerDiscoverySync = new object();
        private Task<IReadOnlyList<InstalledPrinterInfo>> _printerDiscoveryTask;
        internal Func<IReadOnlyList<InstalledPrinterInfo>> DiscoverPrinters { get; set; }
            = WindowsPrinterDiscovery.GetInstalledPrinters;
        private IReadOnlyList<InstalledPrinterInfo> _lastPrinterDiscovery = new List<InstalledPrinterInfo>();

        private const int PrinterDiscoveryTimeoutMilliseconds = 5000;

        private readonly ProductRepository _products;
        private readonly SaleRepository _sales;
        private readonly SettingsRepository _settings;
        private readonly DbMaintenanceRepository _dbMaintenance;
        private readonly SqliteOnlineBackup _onlineBackup;
        private readonly BackupAutomationService _backupAutomation;
        private readonly CatalogImportOutboxRepository _catalogImportOutbox;
        private readonly SupplierRepository _suppliers;
        private readonly CategoryRepository _categories;
        private readonly HeldCartRepository _heldCarts;
        private readonly ShopOfficialSnapshotRepository _officialShopSnapshots;
        private readonly AuditLogRepository _audit = new AuditLogRepository();
        private readonly PosSession _session;
        private readonly PosDbOptions _options;
        private readonly SqliteConnectionFactory _factory;
        private readonly IReceiptPrinter _receiptPrinter = new WindowsSpoolerReceiptPrinter();

        private SaleCompleted _lastCompletedSale;
        private PendingSaleAttempt _pendingSaleAttempt;
        private readonly Func<DateTimeOffset> _utcNow;
        private string _recoveredHoldId;
        private string _recoveredHoldSaleCode;
        private long _snapshotRevision;

        private void InvalidatePendingSaleAttemptIfCartChanged()
        {
            if (_pendingSaleAttempt != null &&
                !_pendingSaleAttempt.MatchesCart(_session.Lines))
            {
                _pendingSaleAttempt = null;
            }
        }

        private async Task ReconcilePendingSaleBeforeCartChangeNoLockAsync(bool abandonUncommitted = true)
        {
            if (_pendingSaleAttempt == null) return;
            // A reported error can occur after COMMIT. Never carry already sold items
            // into a changed cart, nor discard the attempt identity before checking it.
            var persisted = await _sales.GetByCodeAsync(_pendingSaleAttempt.Code).ConfigureAwait(false);
            if (persisted == null)
            {
                if (abandonUncommitted) _pendingSaleAttempt = null;
                return;
            }
            var lines = await _sales.GetLinesBySaleIdAsync(persisted.Id).ConfigureAwait(false);
            if (!_pendingSaleAttempt.MatchesContent(persisted, lines))
                throw new InvalidOperationException(PosLocalization.T("pos.status.saleReconciliationRequired"));
            _lastCompletedSale = new SaleCompleted(persisted, lines);
            _session.Clear();
            _recoveredHoldId = null;
            _recoveredHoldSaleCode = null;
            _pendingSaleAttempt = null;
            _logger.LogInfo("Pending sale reconciled before cart change; persisted sale=" + persisted.Id.ToString(CultureInfo.InvariantCulture));
        }

        public PosWorkflowService() : this(() => DateTimeOffset.UtcNow) { }

        public PosWorkflowService(Func<DateTimeOffset> utcNow) : this(PosDbOptions.Default(), utcNow) { }

        internal PosWorkflowService(PosDbOptions options, Func<DateTimeOffset> utcNow)
        {
            _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            // EnsureCreated spostato in InitializeAsync() per non bloccare il thread UI al primo render

            _factory = new SqliteConnectionFactory(_options);
            _products = new ProductRepository(_factory);
            _sales = new SaleRepository(_factory);
            _settings = new SettingsRepository(_factory);
            _dbMaintenance = new DbMaintenanceRepository(_factory);
            _onlineBackup = new SqliteOnlineBackup(_factory, LogBackupRestoreDiagnostic);
            _backupAutomation = BackupAutomationService.GetOrCreate(
                _factory, AppPaths.BackupsDirectory, LogBackupRestoreDiagnostic);
            _catalogImportOutbox = new CatalogImportOutboxRepository(_factory);
            _suppliers = new SupplierRepository(_factory);
            _categories = new CategoryRepository(_factory);
            _heldCarts = new HeldCartRepository(_factory);
            _officialShopSnapshots = new ShopOfficialSnapshotRepository(_factory);
            _session = new PosSession(new DataProductLookup(_products));
        }

        internal PosWorkflowService(SqliteConnectionFactory initializedFactory, Func<DateTimeOffset> utcNow)
            : this(new PosDbOptions(initializedFactory.DbPath, accessContext: initializedFactory.AccessContext), utcNow)
        {
            // The startup coordinator already recovered and validated this database
            // under its authority lease. Do not reopen exclusive maintenance after login.
            _schemaAlreadyInitialized = true;
        }

        public string DbPath => _options.DbPath;
        public BackupAutomationService BackupAutomation => _backupAutomation;

        public async Task<string> GetCartViewModeAsync()
        {
            return await _settings.GetStringAsync(AppSettingKeys.PosCartViewMode)
                .ConfigureAwait(false);
        }

        public async Task SetCartViewModeAsync(string value)
        {
            // SQLite async APIs can block their caller. Serialize only this
            // preference so a delayed write neither blocks input nor holds the cart gate.
            await _cartViewModeWriteGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(() => _settings.SetStringAsync(AppSettingKeys.PosCartViewMode, value)).ConfigureAwait(false);
            }
            finally
            {
                _cartViewModeWriteGate.Release();
            }
        }

        public Task<IReadOnlyList<ProductDetailsRow>> GetCartProductDetailsAsync(
            IEnumerable<string> barcodes)
        {
            return _products.ListDetailsByBarcodesAsync(barcodes);
        }

        public async Task<bool?> GetUseReceipt42Async()
        {
            var settings = await GetPrinterSettingsAsync().ConfigureAwait(false);
            return ReceiptProfilePolicy.Columns(settings.ReceiptProfile) == 42;
        }

        public async Task SetUseReceipt42Async(bool value, Action demandPermission = null, string actor = "")
        {
            var settings = await GetPrinterSettingsAsync().ConfigureAwait(false);
            settings.ReceiptProfile = ReceiptProfilePolicy.FromLegacy(value);
            await SetPrinterSettingsAsync(settings, demandPermission, actor).ConfigureAwait(false);
        }
        public async Task<PosPrinterSettings> GetPrinterSettingsAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(ReadPrinterSettingsNoLockAsync).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task SetPrinterSettingsAsync(PosPrinterSettings settings, Action demandPermission = null, string actor = "")
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            settings = settings.Copy();
            if (App.IsSafeStart &&
                (settings.ReceiptEnabled ||
                 settings.AutoPrint ||
                 settings.AllowWindowsDefault ||
                 settings.AllowVirtualPrinters ||
                 settings.CashDrawerEnabled ||
                 settings.CashDrawerOpenOnCashSale ||
                 !string.IsNullOrWhiteSpace(settings.PrinterName) ||
                 !string.IsNullOrWhiteSpace(settings.CashDrawerPrinterName) ||
                 !string.Equals(settings.CashDrawerMode, CashDrawerModeDisabled, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    PosLocalization.T("printer.hardwareDisabledSafeStart"));
            }
            if (!ReceiptPrintOptions.IsValidCopyCount(settings.Copies))
                throw new InvalidOperationException(
                    PosLocalization.T("printer.invalidCopies"));

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var hardware = settings.ToHardwareSettings();
                var validation = hardware.Validate();
                if (validation.Count != 0)
                    throw new InvalidOperationException(PosLocalization.T("hardware.invalidSettings") + " " + string.Join(", ", validation));
                if (demandPermission == null)
                    throw new InvalidOperationException(PosLocalization.T("common.userPermissionDenied"));
                demandPermission();
                if (hardware.ReceiptEnabled || hardware.CashDrawerMode == "printer_kick")
                {
                    var inventory = await GetInstalledPrintersAsync().ConfigureAwait(false);
                    if (hardware.ReceiptEnabled)
                        ResolveReceiptPrinterOrThrow(settings, inventory, hardware.AutoPrint, explicitUserAction: !hardware.AutoPrint);
                    if (hardware.CashDrawerMode == "printer_kick") ResolveCashDrawerPrinterOrThrow(settings, inventory);
                }
                await new HardwareSettingsRepository(_settings).SaveAsync(hardware, actor, demandPermission).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<bool> GetAutoPrintAsync()
        {
            var settings = await GetPrinterSettingsAsync().ConfigureAwait(false);
            return settings.AutoPrint;
        }

        public async Task SetAutoPrintAsync(bool value, Action demandPermission = null, string actor = "")
        {
            var settings = await GetPrinterSettingsAsync().ConfigureAwait(false);
            settings.AutoPrint = value;
            await SetPrinterSettingsAsync(settings, demandPermission, actor).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<InstalledPrinterInfo>> GetInstalledPrintersAsync()
        {
            if (App.IsSafeStart)
                return Array.Empty<InstalledPrinterInfo>();

            return (await GetPrinterInventoryAsync().ConfigureAwait(false)).Queues;
        }

        // Even an empty cache must be distinguishable from a successful empty discovery.
        internal async Task<(IReadOnlyList<InstalledPrinterInfo> Queues, bool Fresh)> GetPrinterInventoryAsync()
        {
            if (App.IsSafeStart) return (Array.Empty<InstalledPrinterInfo>(), false);
            Task<IReadOnlyList<InstalledPrinterInfo>> discoveryTask;
            lock (_printerDiscoverySync)
            {
                if (_printerDiscoveryTask == null || _printerDiscoveryTask.IsCompleted)
                {
                    _printerDiscoveryTask = Task.Run<IReadOnlyList<InstalledPrinterInfo>>(() =>
                    {
                        var discovered = DiscoverPrinters();
                        var freshSnapshot = ClonePrinterInventory(discovered, isFresh: true);
                        lock (_printerDiscoverySync)
                        {
                            _lastPrinterDiscovery = ClonePrinterInventory(freshSnapshot, isFresh: true);
                        }

                        return freshSnapshot;
                    });
                }

                discoveryTask = _printerDiscoveryTask;
            }

            var completed = await Task.WhenAny(
                discoveryTask,
                Task.Delay(PrinterDiscoveryTimeoutMilliseconds)).ConfigureAwait(false);
            if (completed == discoveryTask)
            {
                try
                {
                    return (ClonePrinterInventory(
                        await discoveryTask.ConfigureAwait(false),
                        isFresh: true), true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Printer discovery failed; stale cached inventory returned.", ex);
                    lock (_printerDiscoverySync)
                    {
                        return (ClonePrinterInventory(_lastPrinterDiscovery, isFresh: false), false);
                    }
                }
            }

            _logger.LogWarning("Printer discovery timed out; stale cached inventory returned.");
            lock (_printerDiscoverySync)
            {
                return (ClonePrinterInventory(_lastPrinterDiscovery, isFresh: false), false);
            }
        }

        private static IReadOnlyList<InstalledPrinterInfo> ClonePrinterInventory(
            IEnumerable<InstalledPrinterInfo> printers,
            bool isFresh)
        {
            return (printers ?? Enumerable.Empty<InstalledPrinterInfo>())
                .Where(printer => printer != null)
                .Select(printer => printer.CloneWithInventoryFreshness(isFresh))
                .ToList();
        }

        public async Task<string> BuildPrinterTestReceiptAsync(bool use42)
        {
            var shop = await GetShopInfoAsync().ConfigureAwait(false);
            return BuildPrinterTestReceipt(shop, use42, DateTimeOffset.Now);
        }

        public async Task TestReceiptPrinterAsync(
            PosPrinterSettings settings,
            string receiptText,
            bool use42,
            Action demandPermission = null)
        {
            DemandHardwareTestPermission(demandPermission);
            PrinterHardwareSafety.DemandHardwareOutputAllowed();
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (string.IsNullOrWhiteSpace(receiptText))
                throw new InvalidOperationException(PosLocalization.T("printer.receiptTextEmpty"));
            var installedPrinters = await GetInstalledPrintersAsync().ConfigureAwait(false);
            var resolvedPrinter = ResolveReceiptPrinterOrThrow(
                settings,
                installedPrinters,
                automaticAfterSale: false,
                explicitUserAction: true);
            DemandHardwareTestPermission(demandPermission);
            PrinterHardwareSafety.DemandHardwareOutputAllowed();
            await _receiptPrinter.PrintAsync(receiptText, new ReceiptPrintOptions
            {
                PrinterName = resolvedPrinter.Name,
                Copies = 1,
                CharactersPerLine = use42 ? 42 : 32,
                SaleCodeForBarcode = "TEST-NO-SALE",
                UseReceiptHeaderStyle = true
            }).ConfigureAwait(false);
        }

        public async Task<DbRestoreResult> RestoreDbAsync(
            string backupDbPath,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(backupDbPath))
                throw new ArgumentException("backup path is empty");
            if (!File.Exists(backupDbPath))
                throw new FileNotFoundException("Backup file not found.", backupDbPath);

            using var backupMaintenanceLease = await _backupAutomation
                .EnterMaintenanceAsync(cancellationToken).ConfigureAwait(false);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            IDisposable authorizationMaintenanceLease = null;
            IDisposable catalogTransitionLease = null;
            var syncSupervisorStopAttempted = false;
            var restoreInstalled = false;
            PosTrustedDeviceStore trustedDeviceStore = null;
            OnlineSyncGeneration invalidatedGeneration = null;
            try
            {
                authorizationMaintenanceLease =
                    await PosOnlineSyncRevocationLatch
                        .EnterAuthorizationMaintenanceAsync()
                        .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                syncSupervisorStopAttempted = true;
                await PosOnlineSyncSignalBus.StopAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                trustedDeviceStore = new PosTrustedDeviceStore();
                if (trustedDeviceStore.TryRead(out var trustedSession))
                {
                    PosOnlineSyncSupervisorHost.TryCreateGeneration(
                        trustedSession,
                        out invalidatedGeneration);
                }
                catalogTransitionLease = await new CatalogShopTransitionBarrier(_factory)
                    .EnterAsync(cancellationToken)
                    .ConfigureAwait(false);
                var catalogState = new CatalogShopStateRepository(_factory);
                var liveCatalogEpoch = await catalogState.LoadTransitionEpochAsync().ConfigureAwait(false);
                var currentShop = await _officialShopSnapshots.GetAsync().ConfigureAwait(false);
                if (currentShop == null || string.IsNullOrWhiteSpace(currentShop.ShopCode))
                {
                    throw new InvalidOperationException(PosLocalization.T("dbMaintenance.restoreTrustedShopRequired"));
                }

                if (await _sales.HasUnresolvedSalesSyncOutboxAsync().ConfigureAwait(false))
                {
                    _logger.LogWarning("POS DB restore blocked: unresolved sales sync outbox exists.");
                    throw new InvalidOperationException(PosLocalization.T("dbMaintenance.restoreBlockedUnresolvedSales"));
                }

                if (await _catalogImportOutbox.HasUnresolvedAsync().ConfigureAwait(false))
                {
                    _logger.LogWarning("POS DB restore blocked: unresolved catalog import outbox exists.");
                    throw new InvalidOperationException(PosLocalization.T("dbMaintenance.restoreBlockedUnresolvedCatalogImports"));
                }

                if (await new ArticleMutationOutboxRepository(_factory)
                    .CountUnresolvedAsync().ConfigureAwait(false) > 0)
                {
                    _logger.LogWarning(
                        "POS DB restore blocked: unresolved article mutation outbox exists.");
                    throw new InvalidOperationException(
                        PosLocalization.T(
                            "dbMaintenance.restoreBlockedUnresolvedArticleMutations"));
                }

                if (await new ProductImageOperationOutboxRepository(_factory)
                    .CountUnresolvedAsync().ConfigureAwait(false) > 0)
                {
                    _logger.LogWarning(
                        "POS DB restore blocked: unresolved product image outbox exists.");
                    throw new InvalidOperationException(
                        PosLocalization.T(
                            "dbMaintenance.restoreBlockedUnresolvedProductImages"));
                }

                var restoredAt = DateTimeOffset.UtcNow;
                cancellationToken.ThrowIfCancellationRequested();
                var preBackupPath = AllocateDbBackupPath("pos_pre_restore_");
                var integrity = string.Empty;
                var foreignKeys = string.Empty;
                var integrityOk = false;
                var postSwapCommitCompleted = false;
                OperationCanceledException deferredCancellation = null;
                try
                {
                    var coordinator = new SqliteRestoreCoordinator(
                        _factory,
                        _onlineBackup,
                        LogBackupRestoreDiagnostic);
                    var outcome = await coordinator.RestoreAsync(
                            backupDbPath,
                            preBackupPath,
                            currentShop.ShopId,
                            currentShop.ShopCode,
                            liveCatalogEpoch,
                            async liveValidation =>
                            {
                                integrity = liveValidation.IntegrityCheck;
                                foreignKeys = liveValidation.ForeignKeyCheck;
                                integrityOk = liveValidation.IsValid;
                                if (!integrityOk)
                                {
                                    throw new InvalidOperationException(PosLocalization.F(
                                        "dbMaintenance.integrityCheckFailed",
                                        integrity + " / FK: " + foreignKeys));
                                }

                                await new OnlineSyncGenerationRepository(_factory)
                                    .ResetForRestoreAsync(
                                        invalidatedGeneration,
                                        currentShop.ShopId,
                                        currentShop.ShopCode,
                                        restoredAt.ToUnixTimeMilliseconds())
                                    .ConfigureAwait(false);
                                await catalogState
                                    .ResetForRestoreReviewWhileBarrierHeldAsync(
                                        currentShop.ShopId,
                                        currentShop.ShopCode,
                                        liveCatalogEpoch)
                                    .ConfigureAwait(false);

                                await _settings.SetBoolAsync(KeyRestoreNeedsSyncReview, true).ConfigureAwait(false);
                                await _settings.SetStringAsync(KeyRestoreLastCompletedAt, restoredAt.ToString("O", CultureInfo.InvariantCulture)).ConfigureAwait(false);
                                await _settings.SetStringAsync(KeyRestoreLastPreBackupPath, preBackupPath).ConfigureAwait(false);
                                await _settings.SetStringAsync(KeyRestoreLastSourcePath, Path.GetFileName(backupDbPath)).ConfigureAwait(false);
                                await _settings.SetStringAsync(KeyRestoreLastIntegrityCheck, integrity).ConfigureAwait(false);
                                var details = AuditDetails.Kv(
                                    ("backupFile", Path.GetFileName(backupDbPath)),
                                    ("preBackupFile", Path.GetFileName(preBackupPath)),
                                    ("integrity", "ok"),
                                    ("foreignKeys", "ok"),
                                    ("syncReview", "required"));
                                await _audit.AppendAsync(
                                    _options,
                                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                    AuditActions.DbRestore,
                                    details).ConfigureAwait(false);

                                // This is deliberately the final non-throwing
                                // post-swap action. Every pre-restore synchronous
                                // authorization cache is invalid from this point.
                                PosOnlineSyncRevocationLatch
                                    .InvalidateAuthorizationStateWhileMaintenanceHeld();
                                postSwapCommitCompleted = true;
                            },
                            cancellationToken)
                        .ConfigureAwait(false);
                    integrity = outcome.LiveValidation.IntegrityCheck;
                    foreignKeys = outcome.LiveValidation.ForeignKeyCheck;
                    integrityOk = outcome.LiveValidation.IsValid;
                    restoreInstalled = true;
                }
                catch (OperationCanceledException cancellationException)
                    when (postSwapCommitCompleted)
                {
                    // Cancellation observed after the prepared marker is propagated
                    // only after the atomic protocol has reached a valid terminal state.
                    restoreInstalled = true;
                    deferredCancellation = cancellationException;
                }
                catch (InvalidOperationException safetyException)
                    when (IsRestoreSafetyCode(safetyException.Message))
                {
                    throw TranslateRestoreSafetyFailure(safetyException);
                }

                PosOnlineSyncRevocationLatch.RevokeWhileMaintenanceHeld(
                    invalidatedGeneration);
                trustedDeviceStore.Clear();
                if (trustedDeviceStore.HasStoredState())
                {
                    _logger.LogWarning(
                        "POS DB restore left a stale trusted-session file; " +
                        "the authorization epoch and inactive generation " +
                        "tombstone keep it denied.");
                }

                _logger.LogWarning("POS DB restored; sync review required. backupFile=" + Path.GetFileName(backupDbPath) + " preBackupFile=" + Path.GetFileName(preBackupPath));
                if (deferredCancellation != null)
                    throw deferredCancellation;
                return new DbRestoreResult
                {
                    ForeignKeyCheck = foreignKeys,
                    IntegrityCheck = integrity,
                    IntegrityOk = integrityOk,
                    PreRestoreBackupPath = preBackupPath,
                    RestoredFromPath = backupDbPath,
                    SyncReviewRequired = true
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    null,
                    "POS DB restore failed result=" + GetBackupRestoreFailureCode(ex));
                throw;
            }
            finally
            {
                catalogTransitionLease?.Dispose();
                if (syncSupervisorStopAttempted)
                {
                    try
                    {
                        if (restoreInstalled)
                        {
                            await PosOnlineSyncSignalBus
                                .ExitMaintenanceWithoutResumeAsync()
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            authorizationMaintenanceLease?.Dispose();
                            authorizationMaintenanceLease = null;
                            await PosOnlineSyncSignalBus.ResumeAsync()
                                .ConfigureAwait(false);
                        }
                    }
                    catch (Exception resumeEx)
                    {
                        _logger.LogWarning(
                            "POS sync supervisor maintenance exit was deferred.",
                            resumeEx);
                    }
                }
                authorizationMaintenanceLease?.Dispose();
                _gate.Release();
            }
        }

        public async Task<string> IntegrityCheckAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await _dbMaintenance.IntegrityCheckAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task CompleteRestoreSyncReviewAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var result = await new RestoreShopSafetyRepository(_factory)
                    .CompleteReviewAsync()
                    .ConfigureAwait(false);
                if (!result.IsValid)
                {
                    throw new InvalidOperationException(result.Code);
                }

                await _audit.AppendAsync(
                    _options,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    AuditActions.DbRestore,
                    AuditDetails.Kv(("syncReview", "completed"))).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task VacuumAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await _dbMaintenance.VacuumAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task WalCheckpointAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await _dbMaintenance.WalCheckpointAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<DailySalesSummary> GetDailySummaryAsync(DateTime date, bool includeFiscalPrinted = true)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await _sales.GetDailySummaryAsync(date, includeFiscalPrinted).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<DailySalesSummary>> GetDailySummariesAsync(DateTime fromDate, DateTime toDate, bool includeFiscalPrinted = true)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await _sales.GetDailySummariesAsync(fromDate, toDate, includeFiscalPrinted).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Vendite per ora (0-23) del giorno, per grafico orario.</summary>
        public async Task<IReadOnlyList<long>> GetHourlySalesAsync(DateTime date, bool includeFiscalPrinted = true)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await _sales.GetHourlySalesAsync(date, includeFiscalPrinted).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Marca la vendita come documento locale stampato senza rimuoverla da registro o chiusura.</summary>
        public Task MarkPdfPrintedAsync(long saleId)
        {
            return _sales.MarkPdfPrintedAsync(saleId);
        }

        public Task TrySyncPendingSalesAsync()
        {
            return PosOnlineSyncSignalBus.TriggerAsync(
                OnlineSyncLane.SalesOutbox,
                OnlineSyncLaneTrigger.LocalCommit,
                CancellationToken.None);
        }

        public Task<string> ExportDailyCsvAsync(DateTime date) => ExportDailyCsvAsync(date, CancellationToken.None);

        public async Task<string> ExportDailyCsvAsync(DateTime date, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                AppPaths.EnsureCreated();
                var content = await GetDailyCsvContentNoLockAsync(date, true).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var fileName = "daily_" + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv";
                var path = Path.Combine(AppPaths.ExportsDirectory, fileName);
                await Task.Run(() => File.WriteAllText(path, content, Encoding.UTF8)).ConfigureAwait(false);
                return path;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Restituisce il contenuto CSV per un giorno (per Salva con nome).</summary>
        public async Task<string> GetDailyCsvContentAsync(DateTime date, bool includeFiscalPrinted = true)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await GetDailyCsvContentNoLockAsync(date, includeFiscalPrinted).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Restituisce il contenuto CSV per un periodo (per Salva con nome).</summary>
        private Task<string> GetDailyCsvContentNoLockAsync(DateTime date, bool includeFiscalPrinted)
        {
            // Caller owns _gate. SQLite's async methods may run synchronously.
            return Task.Run(async () => BuildSalesCsvContent(
                await _sales.GetSalesForDateAsync(date, includeFiscalPrinted).ConfigureAwait(false)));
        }

        public async Task<string> GetPeriodCsvContentAsync(DateTime fromDate, DateTime toDate, bool includeFiscalPrinted = true)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var from = new DateTimeOffset(fromDate.Date).ToUnixTimeMilliseconds();
                var to = new DateTimeOffset(toDate.Date.AddDays(1)).ToUnixTimeMilliseconds();
                var rows = await _sales.GetSalesBetweenAsync(from, to, null, includeFiscalPrinted).ConfigureAwait(false);
                return BuildSalesCsvContent(rows);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Restituisce CSV per un elenco di date (es. giorni selezionati nello storico).</summary>
        public async Task<string> GetDaysCsvContentAsync(IReadOnlyList<DateTime> dates, bool includeFiscalPrinted = true)
        {
            if (dates == null || dates.Count == 0)
                return SalesCsvHeader() + Environment.NewLine;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var sb = new StringBuilder();
                var headerDone = false;
                foreach (var date in dates)
                {
                    var rows = await _sales.GetSalesForDateAsync(date.Date, includeFiscalPrinted).ConfigureAwait(false);
                    if (rows.Count == 0) continue;
                    if (!headerDone)
                    {
                        sb.AppendLine(SalesCsvHeader());
                        headerDone = true;
                    }
                    foreach (var s in rows)
                    {
                        sb.Append(s.Id).Append(';')
                            .Append(EscapeCsv(s.Code)).Append(';')
                            .Append(s.Kind).Append(';')
                            .Append(s.RelatedSaleId.HasValue ? s.RelatedSaleId.Value.ToString(CultureInfo.InvariantCulture) : string.Empty).Append(';')
                            .Append(s.CreatedAt).Append(';')
                            .Append(s.Total).Append(';')
                            .Append(s.PaidCash).Append(';')
                            .Append(s.PaidCard).Append(';')
                            .Append(s.Change).Append(';')
                            .Append(s.PdfPrinted ? "1" : "0").Append(';')
                            .Append(DocumentStatusForSale(s)).AppendLine();
                    }
                }
                if (!headerDone)
                    sb.AppendLine(SalesCsvHeader());
                return sb.ToString();
            }
            finally
            {
                _gate.Release();
            }
        }

        private static string BuildSalesCsvContent(IReadOnlyList<Sale> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine(SalesCsvHeader());
            foreach (var s in rows)
            {
                sb.Append(s.Id).Append(';')
                    .Append(EscapeCsv(s.Code)).Append(';')
                    .Append(s.Kind).Append(';')
                    .Append(s.RelatedSaleId.HasValue ? s.RelatedSaleId.Value.ToString(CultureInfo.InvariantCulture) : string.Empty).Append(';')
                    .Append(s.CreatedAt).Append(';')
                    .Append(s.Total).Append(';')
                    .Append(s.PaidCash).Append(';')
                    .Append(s.PaidCard).Append(';')
                    .Append(s.Change).Append(';')
                    .Append(s.PdfPrinted ? "1" : "0").Append(';')
                    .Append(DocumentStatusForSale(s)).AppendLine();
            }
            return sb.ToString();
        }

        private static string SalesCsvHeader()
        {
            return "saleId;code;kind;related_sale_id;createdAt;total;paidCash;paidCard;change;pdf_printed;document_status";
        }

        private static string DocumentStatusForSale(Sale sale)
        {
            if (sale == null)
            {
                return "non_disponibile";
            }

            if (sale.PdfPrinted)
            {
                return "boleta_termica_stampata";
            }

            return sale.PaidCash > 0 ? "non_stampata_contanti" : "non_stampata_policy_carta";
        }

        public async Task<string> BackupDbAsync(
            CancellationToken cancellationToken = default(CancellationToken))
        {
            try
            {
                var result = await _backupAutomation.BackupNowAsync(cancellationToken).ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    _logger.LogWarning("POS DB backup result=" + result.Code);
                    throw new InvalidOperationException("Backup result=" + result.Code);
                }
                _logger.LogInfo("POS DB backup created: " + Path.GetFileName(result.Path));
                return result.Path;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    null,
                    "POS DB backup failed result=" + GetBackupRestoreFailureCode(ex));
                throw;
            }
        }

        private string AllocateDbBackupPath(string prefix)
        {
            AppPaths.EnsureCreated();

            if (!File.Exists(_options.DbPath))
                throw new FileNotFoundException("Current POS database not found; backup path was not allocated.");

            var safePrefix = string.IsNullOrWhiteSpace(prefix) ? "pos_backup_" : prefix;
            Directory.CreateDirectory(AppPaths.BackupsDirectory);
            for (var attempt = 0; attempt < 16; attempt++)
            {
                var fileName = safePrefix +
                    DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) +
                    "_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".db";
                var outputPath = Path.Combine(AppPaths.BackupsDirectory, fileName);
                if (!File.Exists(outputPath))
                    return outputPath;
            }

            throw new IOException("Unable to allocate a unique backup file name.");
        }

        private void LogBackupRestoreDiagnostic(BackupRestoreDiagnostic diagnostic)
        {
            if (diagnostic != null)
                _logger.LogInfo(diagnostic.ToSafeLogLine());
        }

        private static string GetBackupRestoreFailureCode(Exception failure)
        {
            if (failure is OperationCanceledException)
                return "cancelled";
            if (failure is UnauthorizedAccessException)
                return "access_denied";
            if (failure is FileNotFoundException)
                return "source_missing";
            if (failure is InvalidDataException)
                return "invalid_database";
            if (failure is TimeoutException)
                return "fence_timeout";
            if (failure is IOException)
                return "io_failure";
            if (failure is InvalidOperationException)
                return "safety_rejected";
            return "unexpected_failure";
        }

        private static bool IsRestoreSafetyCode(string code)
        {
            return string.Equals(code, "restore_live_sales_outbox_unresolved", StringComparison.Ordinal) ||
                string.Equals(code, "restore_live_catalog_outbox_unresolved", StringComparison.Ordinal) ||
                string.Equals(code, "restore_live_article_outbox_unresolved", StringComparison.Ordinal) ||
                string.Equals(code, "restore_live_product_image_outbox_unresolved", StringComparison.Ordinal) ||
                string.Equals(code, "restore_live_shop_changed", StringComparison.Ordinal) ||
                string.Equals(code, "restore_live_catalog_shop_mismatch", StringComparison.Ordinal) ||
                string.Equals(code, "restore_live_catalog_epoch_changed", StringComparison.Ordinal);
        }

        private static InvalidOperationException TranslateRestoreSafetyFailure(
            InvalidOperationException failure)
        {
            var code = failure?.Message ?? string.Empty;
            if (string.Equals(code, "restore_live_sales_outbox_unresolved", StringComparison.Ordinal))
                return new InvalidOperationException(PosLocalization.T("dbMaintenance.restoreBlockedUnresolvedSales"), failure);
            if (string.Equals(code, "restore_live_catalog_outbox_unresolved", StringComparison.Ordinal))
                return new InvalidOperationException(PosLocalization.T("dbMaintenance.restoreBlockedUnresolvedCatalogImports"), failure);
            if (string.Equals(code, "restore_live_article_outbox_unresolved", StringComparison.Ordinal))
            {
                return new InvalidOperationException(
                    PosLocalization.T("dbMaintenance.restoreBlockedUnresolvedArticleMutations"),
                    failure);
            }
            if (string.Equals(code, "restore_live_product_image_outbox_unresolved", StringComparison.Ordinal))
            {
                return new InvalidOperationException(
                    PosLocalization.T("dbMaintenance.restoreBlockedUnresolvedProductImages"),
                    failure);
            }
            return new InvalidOperationException(code, failure);
        }

        public async Task InitializeAsync()
        {
            if (!_schemaAlreadyInitialized)
            {
                await new AtomicRestoreInstaller().RecoverInterruptedInstallAsync(_options.DbPath).ConfigureAwait(false);
                await Task.Run(() => DbInitializer.EnsureCreated(_options)).ConfigureAwait(false);
            }

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                _logger.LogInfo("POS initialize start");
                await EnsureDemoProductsAsync().ConfigureAwait(false);
                _logger.LogInfo("POS initialize done");
                _backupAutomation.Start();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "POS initialize failed");
                throw;
            }
            finally
            {
                _gate.Release();
            }
        }

        public Task<PosWorkflowSnapshot> AddByBarcodeAsync(string barcode) => AddByBarcodeAsync(barcode, null);

        internal async Task<PosWorkflowSnapshot> AddByBarcodeAsync(string barcode, int? absoluteQuantity)
        {
            DemandHistoricalCartAvailable();
            var measurement = PosScanMeasurement.Current;
            measurement?.ServiceStarted();
            using (PosScanMeasurement.Measure("gate_wait"))
                await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                var workerWait = PosScanMeasurement.Measure("worker_queue");
                return await Task.Run(async () =>
                {
                    workerWait?.Dispose();
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(false).ConfigureAwait(false);
                    var code = (barcode ?? string.Empty).Trim();
                    _logger.LogInfo("POS add barcode: " + code);
                    var snapshot = await _session.WithScanRollbackAsync(async () =>
                    {
                        using (PosScanMeasurement.Measure("product_lookup_update"))
                            await _session.AddByBarcodeAsync(code, absoluteQuantity).ConfigureAwait(false);
                        return await BuildSnapshotAsync(PosLocalization.T("pos.status.itemAdded")).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return snapshot;
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "POS add barcode failed");
                throw;
            }
            finally
            {
                _gate.Release();
                measurement?.ServiceCompleted();
            }
        }

        public Task<PosWorkflowSnapshot> AddManualPriceAsync(int unitPriceMinor) => AddManualPriceAsync(unitPriceMinor, null);

        internal async Task<PosWorkflowSnapshot> AddManualPriceAsync(int unitPriceMinor, int? absoluteQuantity)
        {
            DemandHistoricalCartAvailable();
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    _logger.LogInfo("POS add manual price: " + unitPriceMinor);
                    await _session.AddManualPriceAsync(unitPriceMinor, null, absoluteQuantity).ConfigureAwait(false);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(PosLocalization.T("pos.status.manualItemAdded"));
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "POS add manual price failed");
                throw;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task CreateProductAsync(string barcode, string name, int unitPriceMinor)
        {
            await CreateProductFullAsync(barcode, name, unitPriceMinor, 0, null, null, 0).ConfigureAwait(false);
        }

        /// <summary>Overload con supplier/category by name (no IDs). Nome puo essere vuoto: usa una label localizzata.</summary>
        public async Task CreateProductFullAsync(
            string barcode,
            string name,
            int unitPriceMinor,
            int purchasePriceMinor,
            string supplierName,
            string categoryName,
            int stockQty)
        {
            var productName = (name ?? string.Empty).Trim();
            if (productName.Length == 0) productName = PosLocalization.T("products.productWithoutCode");
            await CreateProductFullAsync(barcode, productName, unitPriceMinor, purchasePriceMinor, null, supplierName ?? string.Empty, null, categoryName ?? string.Empty, stockQty).ConfigureAwait(false);
        }

        public async Task CreateProductFullAsync(
            string barcode,
            string name,
            int unitPriceMinor,
            int purchasePriceMinor,
            int? supplierId,
            string supplierName,
            int? categoryId,
            string categoryName,
            int stockQty)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var code = (barcode ?? string.Empty).Trim();
                var productName = (name ?? string.Empty).Trim();
                if (code.Length == 0) throw new ArgumentException(PosLocalization.T("products.barcodeRequired"));
                if (productName.Length == 0) throw new ArgumentException(PosLocalization.T("products.nameRequired"));
                if (unitPriceMinor < 0) throw new ArgumentException(PosLocalization.T("products.priceInvalid"));
                if (purchasePriceMinor < 0) purchasePriceMinor = 0;
                if (stockQty < 0) stockQty = 0;

                await _products.CreateLocalArticleAsync(
                    new LocalArticleCreateRequest
                    {
                        Barcode = code,
                        PrimaryName = productName,
                        RetailPrice = unitPriceMinor,
                        PurchasePrice = purchasePriceMinor,
                        SupplierId = supplierId,
                        SupplierName = supplierName ?? string.Empty,
                        CategoryId = categoryId,
                        CategoryName = categoryName ?? string.Empty,
                        InitialStock = stockQty,
                        OccurredAt = DateTimeOffset.UtcNow
                    },
                    ProductWriteOrigin.LocalUserSave).ConfigureAwait(false);
                PosOnlineSyncSignalBus.Signal(
                    OnlineSyncLane.ArticleMutationOutbox,
                    OnlineSyncLaneTrigger.LocalCommit);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Aggiorna nome e prezzo prodotto in DB e aggiorna la riga in carrello. Ritorna snapshot aggiornato.</summary>
        public async Task<PosWorkflowSnapshot> UpdateProductAsync(string barcode, string name, long unitPriceMinor)
        {
            var code = (barcode ?? string.Empty).Trim();
            if (code.Length == 0) return await GetSnapshotAsync().ConfigureAwait(true);

            var product = await _products.GetByBarcodeAsync(code).ConfigureAwait(false);
            if (product == null) return await GetSnapshotAsync().ConfigureAwait(true);

            var current = await _products.GetDetailsByIdAsync(product.Id)
                .ConfigureAwait(false);
            if (current == null)
                return await GetSnapshotAsync().ConfigureAwait(true);
            await _products.UpdateLocalArticleAsync(
                new LocalArticleUpdateRequest
                {
                    ProductId = current.Id,
                    Barcode = current.Barcode,
                    PrimaryName = name ?? string.Empty,
                    RetailPrice = unitPriceMinor,
                    PurchasePrice = current.PurchasePrice,
                    SupplierId = current.SupplierId,
                    SupplierName = current.SupplierName,
                    CategoryId = current.CategoryId,
                    CategoryName = current.CategoryName,
                    StockQuantity = current.StockQty,
                    ItemNumber = current.ArticleCode,
                    SecondaryName = current.Name2,
                    StockReason = "count_correction",
                    OccurredAt = DateTimeOffset.UtcNow
                },
                ProductWriteOrigin.LocalUserSave).ConfigureAwait(false);
            PosOnlineSyncSignalBus.Signal(
                OnlineSyncLane.ArticleMutationOutbox,
                OnlineSyncLaneTrigger.LocalCommit);

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await ReconcilePendingSaleBeforeCartChangeNoLockAsync().ConfigureAwait(false);
                _session.SetLineUnitPrice(code, unitPriceMinor);
                InvalidatePendingSaleAttemptIfCartChanged();
                return await BuildSnapshotAsync(PosLocalization.T("pos.status.priceUpdated"));
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Sincronizza la riga carrello con il catalogo (prezzo/nome). Se il prodotto non è più in DB, rimuove la riga. Usato dopo Modifica prodotto -> Salva.</summary>
        public async Task<PosWorkflowSnapshot> SyncCartLineFromCatalogAsync(string barcode)
        {
            var code = (barcode ?? string.Empty).Trim();
            if (code.Length == 0)
                return await GetSnapshotAsync().ConfigureAwait(false);

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync().ConfigureAwait(false);
                    var line = _session.Lines.FirstOrDefault(x => string.Equals(x.Barcode, code, StringComparison.Ordinal));
                    if (line == null)
                        return await BuildSnapshotAsync(string.Empty).ConfigureAwait(false);

                    var product = await _products.GetByBarcodeAsync(code).ConfigureAwait(false);

                    if (product == null)
                    {
                        _session.SetQuantity(code, 0);
                        InvalidatePendingSaleAttemptIfCartChanged();
                        return await BuildSnapshotAsync(PosLocalization.T("pos.status.productRemovedFromCartMissing")).ConfigureAwait(false);
                    }

                    _session.SetLineUnitPrice(code, product.UnitPrice);
                    _session.SetLineName(code, product.Name ?? string.Empty);
                    InvalidatePendingSaleAttemptIfCartChanged();

                    return await BuildSnapshotAsync(PosLocalization.T("pos.status.catalogSynced")).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<Data.Repositories.SupplierListItem>> GetSuppliersAsync()
        {
            return await _suppliers.ListAllAsync().ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<Data.Repositories.CategoryListItem>> GetCategoriesAsync()
        {
            return await _categories.ListAllAsync().ConfigureAwait(false);
        }

        public async Task<PosSaleResult> CompleteSaleAsync(
            PosPaymentInfo payment,
            OperatorSession operatorSession,
            string saleCode = null,
            long? createdAtMs = null,
            ReceiptShopInfo receiptShopSnapshot = null)
        {
            if (IsHistoricalMaintenanceActive) throw new InvalidOperationException("historical_maintenance_active");
            if (payment == null) throw new ArgumentNullException(nameof(payment));
            if (operatorSession == null)
                throw new ArgumentNullException(nameof(operatorSession));

            string authorizationDeniedCode = null;
            var authorizationDeniedOperatorAuthorityVersion =
                long.MinValue;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                if (_session.Lines.Count == 0)
                    throw new PosException(PosErrorCode.EmptyCart);

                var total = _session.Total;
                if (!payment.IsValid(total))
                    throw new InvalidOperationException(PosLocalization.T("pos.status.invalidPayment"));

                var effectiveCreated = (createdAtMs.HasValue && createdAtMs.Value != 0) ? createdAtMs.Value : (long?)null;
                var sale = new Sale
                {
                    Code = _recoveredHoldSaleCode ?? (!string.IsNullOrWhiteSpace(saleCode) ? saleCode : SaleCodeGenerator.NewCode("V")),
                    HeldCartId = _recoveredHoldId,
                    CreatedAt = effectiveCreated ?? UnixTime.NowMs(),
                    Total = total,
                    PaidCash = payment.CashAmountMinor,
                    PaidCard = payment.CardAmountMinor,
                    Change = payment.GetChangeMinor(total),
                };

                var saleLines = _session.Lines.Select(x => new SaleLine
                {
                    ProductId = x.ProductId,
                    ManualPriceEvidence = x.ManualPriceEvidence,
                    Barcode = x.Barcode,
                    Name = x.Name,
                    Quantity = x.Quantity,
                    UnitPrice = x.UnitPrice,
                    LineTotal = x.LineTotal
                }).ToList();

                var shop = FreezeReceiptShopInfo(
                    receiptShopSnapshot ?? await GetShopInfoNoLockAsync().ConfigureAwait(false));
                sale.ReceiptShopSnapshotJson = SerializeReceiptShopSnapshot(shop);
                var authorizationUse = await operatorSession
                    .BeginAuthorizationUseAsync(
                        PermissionCodes.PosPay,
                        PosLocalization.T("operations.pay"))
                    .ConfigureAwait(false);
                long saleId;
                using (authorizationUse)
                {
                    PendingSaleAttempt saleAttempt = null;
                    var createdSaleAttempt = false;
                    try
                    {
                        var authorizationCommitGuard =
                            authorizationUse.CommitGuard;
                        authorizationCommitGuard.DemandStillValid();
                        sale.OperatorId =
                            authorizationCommitGuard.OperatorId;
                        if (_pendingSaleAttempt != null)
                        {
                            if (!_pendingSaleAttempt.MatchesContent(
                                    sale,
                                    saleLines) ||
                                !_pendingSaleAttempt.MatchesAuthority(
                                    authorizationCommitGuard))
                            {
                                throw new InvalidOperationException(
                                    "La vendita in sospeso non corrisponde al tentativo corrente; è richiesta la riconciliazione.");
                            }
                            saleAttempt = _pendingSaleAttempt;
                            saleAttempt.ApplyIdentity(sale);
                            shop = TryDeserializeReceiptShopSnapshot(
                                sale.ReceiptShopSnapshotJson) ??
                                throw new InvalidOperationException(
                                    "Lo snapshot della vendita in sospeso non è valido.");
                        }
                        else
                        {
                            saleAttempt = new PendingSaleAttempt(
                                sale,
                                saleLines,
                                authorizationCommitGuard);
                            _pendingSaleAttempt = saleAttempt;
                            createdSaleAttempt = true;
                        }
                        try
                        {
                            saleId = await _sales.InsertAuthorizedSaleAsync(
                                    sale,
                                    saleLines,
                                    authorizationCommitGuard)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            // A lost response can follow a committed stock movement.
                            CatalogEvents.AdvanceRevision();
                        }
                        if (ReferenceEquals(
                                _pendingSaleAttempt,
                                saleAttempt))
                        {
                            _pendingSaleAttempt = null;
                        }
                    }
                    catch (PosAuthorizationLeaseException)
                    {
                        if (createdSaleAttempt &&
                            ReferenceEquals(
                                _pendingSaleAttempt,
                                saleAttempt))
                        {
                            _pendingSaleAttempt = null;
                        }
                        // The outer denial handler runs only after both the
                        // authorization-use lease and workflow gate release.
                        throw;
                    }
                }
                sale.Id = saleId;
                QueueSalesOutboxSyncNoThrow();

                var completed = new SaleCompleted(sale, saleLines);
                _lastCompletedSale = completed;
                _session.Clear();
                _recoveredHoldId = null;
                _recoveredHoldSaleCode = null;
                var snapshot = await BuildSnapshotAsync(PosLocalization.T("pos.status.saleCompleted"));

                return new PosSaleResult
                {
                    SaleId = sale.Id,
                    OperatorId = sale.OperatorId,
                    SaleCode = sale.Code,
                    TotalMinor = sale.Total,
                    PaidMinor = sale.PaidCash + sale.PaidCard,
                    ChangeMinor = sale.Change,
                    CreatedAtMs = sale.CreatedAt,
                    Receipt42 = BuildReceiptPreview(completed, true, shop),
                    Receipt32 = BuildReceiptPreview(completed, false, shop),
                    Snapshot = snapshot
                };
            }
            catch (PosAuthorizationLeaseException ex)
            {
                authorizationDeniedCode = ex.Code;
                authorizationDeniedOperatorAuthorityVersion =
                    ex.OperatorAuthorityVersion;
                _logger.LogError(
                    ex,
                    "POS complete sale authorization denied");
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "POS complete sale failed");
                throw;
            }
            finally
            {
                _gate.Release();
                if (!string.IsNullOrWhiteSpace(
                        authorizationDeniedCode))
                {
                    try
                    {
                        operatorSession.HandleAuthorizationUseDenied(
                            authorizationDeniedCode,
                            authorizationDeniedOperatorAuthorityVersion);
                    }
                    catch (Exception denialHandlingError)
                    {
                        // The original authorization denial remains the public
                        // failure. Operator authority is cleared before session
                        // notifications are raised.
                        _logger.LogError(
                            denialHandlingError,
                            "POS authorization denial handling failed");
                    }
                }
            }
        }

        public async Task<RefundPreviewModel> BuildRefundPreviewAsync(long originalSaleId)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DbInitializer.EnsureCreated(_options);
                var sale = await _sales.GetByIdAsync(originalSaleId).ConfigureAwait(false);
                if (sale == null)
                    throw new InvalidOperationException(PosLocalization.T("pos.status.saleNotFound"));
                if (sale.Kind != (int)SaleKind.Sale)
                    throw new InvalidOperationException(PosLocalization.T("refund.onlyNormalSalesRefundable"));

                var lines = await _sales.GetReturnableLinesAsync(originalSaleId).ConfigureAwait(false);
                var economics = await _sales
                    .GetReversalEconomicsSnapshotAsync(originalSaleId)
                    .ConfigureAwait(false);
                var rows = lines.Select(x => new RefundPreviewLine
                {
                    OriginalLineId = x.OriginalLineId,
                    ProductId = x.ProductId,
                    Barcode = x.Barcode ?? string.Empty,
                    Name = x.Name ?? string.Empty,
                    UnitPriceMinor = x.UnitPrice,
                    SoldQty = x.SoldQty,
                    RefundedQty = x.RefundedQty,
                    RemainingQty = x.RemainingQty,
                    QtyToRefund = 0
                }).ToList();
                var remainingGross = rows.Sum(x => (long)x.RemainingQty * x.UnitPriceMinor);
                var maxRefundable = remainingGross == 0
                    ? 0
                    : -ReversalEconomicsPolicy.Calculate(economics, remainingGross).NetClp;

                return new RefundPreviewModel
                {
                    OriginalSaleId = sale.Id,
                    OriginalSaleCode = sale.Code ?? string.Empty,
                    OriginalCreatedAtMs = sale.CreatedAt,
                    OriginalTotalMinor = sale.Total,
                    IsAlreadyVoided = sale.VoidedBySaleId.HasValue,
                    Economics = economics,
                    Lines = rows,
                    MaxRefundableMinor = maxRefundable
                };
            }
            finally
            {
                _gate.Release();
            }
        }

        internal async Task<RefundCreateResult> CreateRefundAsync(
            RefundCreateRequest req, bool useReceipt42, bool autoPrint,
            OperatorSession operatorSession, OperatorSession.ReversalAuthorizationGrant authorizationGrant)
        {
            if (req == null) throw new ArgumentNullException(nameof(req));
            if (req.OriginalSaleId <= 0) throw new ArgumentException("invalid original sale id");
            if (operatorSession == null) throw new ArgumentNullException(nameof(operatorSession));

            var effectiveAutoPrint = autoPrint && !App.IsSafeStart;
            string authorizationDeniedCode = null;
            var authorizationDeniedVersion = long.MinValue;
            RefundCreateResult result;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DbInitializer.EnsureCreated(_options);
                var original = await _sales.GetByIdAsync(req.OriginalSaleId).ConfigureAwait(false);
                if (original == null)
                    throw new InvalidOperationException(PosLocalization.T("refund.originalSaleNotFound"));
                if (original.Kind != (int)SaleKind.Sale)
                    throw new InvalidOperationException(PosLocalization.T("refund.saleNotRefundable"));

                var returnable = await _sales.GetReturnableLinesAsync(req.OriginalSaleId).ConfigureAwait(false);
                var economics = await _sales
                    .GetReversalEconomicsSnapshotAsync(req.OriginalSaleId)
                    .ConfigureAwait(false);
                var returnableMap = returnable.ToDictionary(x => x.OriginalLineId, x => x);
                if (returnableMap.Count == 0)
                    throw new InvalidOperationException(PosLocalization.T("refund.noRefundableLines"));

                var selected = new List<RefundLineRequest>();
                if (req.IsFullVoid)
                {
                    if (original.VoidedBySaleId.HasValue)
                        throw new InvalidOperationException(PosLocalization.T("refund.saleAlreadyVoided"));
                    foreach (var x in returnable)
                    {
                        if (x.RemainingQty <= 0) continue;
                        selected.Add(new RefundLineRequest
                        {
                            OriginalLineId = x.OriginalLineId,
                            ProductId = x.ProductId,
                            Barcode = x.Barcode ?? string.Empty,
                            Name = x.Name ?? string.Empty,
                            UnitPriceMinor = x.UnitPrice,
                            QtyToRefund = x.RemainingQty
                        });
                    }
                }
                else
                {
                    foreach (var line in req.Lines ?? new List<RefundLineRequest>())
                    {
                        if (line == null || line.QtyToRefund <= 0) continue;
                        if (!returnableMap.TryGetValue(line.OriginalLineId, out var source))
                            throw new InvalidOperationException(PosLocalization.T("refund.invalidRefundLine"));
                        if (line.QtyToRefund > source.RemainingQty)
                            throw new InvalidOperationException(PosLocalization.T("refund.quantityTooHigh"));

                        selected.Add(new RefundLineRequest
                        {
                            OriginalLineId = source.OriginalLineId,
                            ProductId = source.ProductId,
                            Barcode = source.Barcode ?? string.Empty,
                            Name = source.Name ?? string.Empty,
                            UnitPriceMinor = source.UnitPrice,
                            QtyToRefund = line.QtyToRefund
                        });
                    }
                }

                if (selected.Count == 0)
                    throw new InvalidOperationException(PosLocalization.T("refund.noSelectedLines"));

                var selectedGross = selected.Sum(x => (long)x.QtyToRefund * x.UnitPriceMinor);
                if (selectedGross <= 0)
                    throw new InvalidOperationException(PosLocalization.T("refund.invalidTotal"));
                var allocation = ReversalEconomicsPolicy.Calculate(economics, selectedGross);
                var refundPositiveTotal = -allocation.NetClp;
                if (refundPositiveTotal <= 0)
                    throw new InvalidOperationException(PosLocalization.T("refund.invalidTotal"));

                var cash = req.Payment == null ? 0 : req.Payment.CashMinor;
                var card = req.Payment == null ? 0 : req.Payment.CardMinor;
                if (cash < 0 || card < 0)
                    throw new InvalidOperationException(PosLocalization.T("refund.invalidPayment"));
                if (cash + card != refundPositiveTotal)
                    throw new InvalidOperationException(PosLocalization.T("refund.splitMismatch"));

                var refundSale = new Sale
                {
                    Code = SaleCodeGenerator.NewCode("R"),
                    CreatedAt = UnixTime.NowMs(),
                    Kind = req.IsFullVoid ? (int)SaleKind.Void : (int)SaleKind.Refund,
                    RelatedSaleId = original.Id,
                    Reason = (req.Reason ?? string.Empty).Trim(),
                    Total = allocation.NetClp,
                    PaidCash = -Math.Abs(cash),
                    PaidCard = -Math.Abs(card),
                    Change = 0
                };
                var shop = FreezeReceiptShopInfo(
                    await GetShopInfoNoLockAsync().ConfigureAwait(false));
                refundSale.ReceiptShopSnapshotJson = SerializeReceiptShopSnapshot(shop);

                var refundLines = selected.Select(x => new SaleLine
                {
                    ProductId = x.ProductId,
                    Barcode = x.Barcode ?? string.Empty,
                    Name = x.Name ?? string.Empty,
                    Quantity = x.QtyToRefund,
                    UnitPrice = x.UnitPriceMinor,
                    LineTotal = -Math.Abs(x.QtyToRefund * x.UnitPriceMinor),
                    RelatedOriginalLineId = x.OriginalLineId
                }).ToList();

                using (var authorizationUse = await operatorSession.BeginReversalAuthorizationUseAsync(
                    authorizationGrant, req.IsFullVoid, PosLocalization.T("sales.refundVoid")).ConfigureAwait(false))
                {
                    refundSale.OperatorId = authorizationUse.CommitGuard.OperatorId;
                    await _sales.InsertAuthorizedRefundOrVoidAsync(
                        refundSale,
                        refundLines,
                        req.IsFullVoid ? original.Id : (long?)null,
                        AuditActions.RefundCreate,
                        savedRefundSaleId =>
                        {
                            var voided = req.IsFullVoid ? "true" : "false";
                            return AuditDetails.Kv(new (string k, string v)[]
                            {
                                ("originalSaleId", original.Id.ToString()),
                                ("refundSaleId", savedRefundSaleId.ToString()),
                                ("isFullVoid", req.IsFullVoid.ToString()),
                                ("voided", voided),
                                ("totalMinor", refundSale.Total.ToString()),
                                ("lines", refundLines.Count.ToString())
                            });
                        }, authorizationUse.CommitGuard).ConfigureAwait(false);
                    CatalogEvents.AdvanceRevision();
                }

                var completed = new SaleCompleted(refundSale, refundLines);
                QueueSalesOutboxSyncNoThrow();
                var receipt42 = BuildRefundReceiptPreview(completed, true, shop);
                var receipt32 = BuildRefundReceiptPreview(completed, false, shop);

                result = new RefundCreateResult
                {
                    RefundSaleId = refundSale.Id,
                    RefundSaleCode = refundSale.Code,
                    Receipt42 = receipt42,
                    Receipt32 = receipt32,
                    TotalMinor = refundSale.Total
                };
            }
            catch (PosAuthorizationLeaseException ex)
            {
                authorizationDeniedCode = ex.Code;
                authorizationDeniedVersion = ex.OperatorAuthorityVersion;
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "POS create refund failed");
                throw;
            }
            finally
            {
                _gate.Release();
                if (authorizationDeniedCode != null)
                {
                    try { operatorSession.HandleAuthorizationUseDenied(authorizationDeniedCode, authorizationDeniedVersion); }
                    catch (Exception ex) { _logger.LogError(ex, "POS refund authorization denial handling failed"); }
                }
            }

            // Discovery, request preparation and queue submission all happen after
            // the durable movement. A print retry only reads this persisted ID.
            if (effectiveAutoPrint)
            {
                try
                {
                    var submission = await PrintReceiptTextAsync(useReceipt42 ? result.Receipt42 : result.Receipt32,
                        useReceipt42, "REFUND_" + result.RefundSaleCode, automaticAfterSale: true).ConfigureAwait(false);
                    submission.RequireQueued();
                    result.PrintStatus = RefundPrintStatus.Accepted;
                }
                catch (Exception printEx)
                {
                    _logger.LogError(printEx, "POS refund print failed");
                    result.PrintStatus = RefundPrintStatus.Failed;
                    result.PrintError = PosPrintResult.Failure(printEx).Message;
                }
            }

            return result;
        }

        public async Task<PosWorkflowSnapshot> IncreaseQtyAsync(string barcode)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    var line = _session.Lines.FirstOrDefault(x => string.Equals(x.Barcode, barcode, StringComparison.Ordinal));
                    if (line == null) return await BuildSnapshotAsync(string.Empty);
                    _session.SetQuantity(line.Barcode, line.Quantity + 1);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(PosLocalization.F("pos.status.quantityPlus", 1));
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PosWorkflowSnapshot> DecreaseQtyAsync(string barcode)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    var line = _session.Lines.FirstOrDefault(x => string.Equals(x.Barcode, barcode, StringComparison.Ordinal));
                    if (line == null) return await BuildSnapshotAsync(string.Empty);
                    var next = line.Quantity - 1;
                    if (next < 1) next = 1;
                    _session.SetQuantity(line.Barcode, next);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(PosLocalization.F("pos.status.quantityMinus", 1));
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Imposta la quantità della riga con il barcode dato (0 = rimuovi riga).</summary>
        public async Task<PosWorkflowSnapshot> SetQtyAsync(string barcode, int qty)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    var code = (barcode ?? string.Empty).Trim();
                    if (code.Length == 0) return await BuildSnapshotAsync(string.Empty);
                    var line = _session.Lines.FirstOrDefault(x => string.Equals(x.Barcode, code, StringComparison.Ordinal));
                    if (line == null) return await BuildSnapshotAsync(string.Empty);
                    _session.SetQuantity(code, qty <= 0 ? 0 : qty);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(PosLocalization.F("pos.status.quantityUpdated", qty));
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "POS SetQty failed");
                throw;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Updates only the original line identity, even after removals or a cart replacement.</summary>
        public async Task<PosWorkflowSnapshot> SetQtyByLineAsync(string lineKey, int qty)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    var line = _session.Lines.FirstOrDefault(x => string.Equals(x.LineKey, lineKey, StringComparison.Ordinal));
                    if (line == null || DiscountKeys.IsDiscount(line.Barcode ?? ""))
                        return await BuildSnapshotAsync(string.Empty);
                    _session.SetQuantity(line.Barcode ?? "", qty <= 0 ? 0 : qty);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(PosLocalization.F("pos.status.quantityUpdated", qty));
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "POS SetQtyByLine failed");
                throw;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PosWorkflowSnapshot> RemoveLineAsync(string barcode)
        {
            DemandHistoricalCartAvailable();
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    _session.RemoveLine(barcode);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(PosLocalization.T("pos.status.lineRemoved"));
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PosWorkflowSnapshot> ApplyCartDiscountPercentAsync(int percent)
        {
            DemandHistoricalCartAvailable();
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    _session.ApplyCartDiscountPercent(percent);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(percent <= 0 ? PosLocalization.T("pos.status.cartDiscountRemoved") : PosLocalization.T("pos.status.cartDiscountApplied"));
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PosWorkflowSnapshot> ApplyLineDiscountPercentAsync(string barcode, int percent)
        {
            DemandHistoricalCartAvailable();
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    _session.ApplyLineDiscountPercent(barcode, percent);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(percent <= 0 ? PosLocalization.T("pos.status.discountRemoved") : PosLocalization.T("pos.status.discountUpdated"));
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PosWorkflowSnapshot> ApplyLineDiscountAmountAsync(string barcode, int amountMinor)
        {
            DemandHistoricalCartAvailable();
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    _session.ApplyLineDiscountAmount(barcode, amountMinor);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(PosLocalization.T("pos.status.amountDiscountApplied"));
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Applica sconto riga impostando il prezzo unitario finale desiderato (sempre unitario, non totale riga). 0 = rimuovi sconto.</summary>
        public async Task<PosWorkflowSnapshot> ApplyLineDiscountByFinalPriceAsync(string barcode, long finalUnitPriceMinor)
        {
            DemandHistoricalCartAvailable();
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    _session.ApplyLineDiscountByFinalUnitPrice(barcode, finalUnitPriceMinor);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(PosLocalization.T("pos.status.discountUpdated"));
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PosWorkflowSnapshot> ClearCartDiscountAsync()
        {
            DemandHistoricalCartAvailable();
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    _session.ClearCartDiscount();
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(PosLocalization.T("pos.status.cartDiscountRemoved"));
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<RecentSaleItem>> GetRecentSalesAsync(int limit = 20)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var rows = await _sales.LastSalesAsync(limit).ConfigureAwait(false);
                return rows.Select(x => new RecentSaleItem
                {
                    SaleId = x.Id,
                    SaleCode = x.Code ?? string.Empty,
                    CreatedAtMs = x.CreatedAt,
                    TotalMinor = x.Total,
                    Kind = x.Kind,
                    RelatedSaleId = x.RelatedSaleId,
                    VoidedBySaleId = x.VoidedBySaleId
                }).ToList();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<RecentSaleItem>> GetSalesBetweenAsync(long fromMs, long toMs, int? operatorId = null, bool includeFiscalPrinted = true)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var rows = await _sales.GetSalesBetweenAsync(fromMs, toMs, operatorId, includeFiscalPrinted).ConfigureAwait(false);
                return rows.Select(x => new RecentSaleItem
                {
                    SaleId = x.Id,
                    SaleCode = x.Code ?? string.Empty,
                    CreatedAtMs = x.CreatedAt,
                    TotalMinor = x.Total,
                    Kind = x.Kind,
                    RelatedSaleId = x.RelatedSaleId,
                    VoidedBySaleId = x.VoidedBySaleId
                }).ToList();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<RecentSaleItem>> GetSalesByCodeFilterAsync(string codeFilter, bool includeFiscalPrinted = true)
        {
            if (string.IsNullOrWhiteSpace(codeFilter))
                return Array.Empty<RecentSaleItem>();
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var rows = await _sales.GetByCodeLikeAsync(codeFilter, includeFiscalPrinted).ConfigureAwait(false);
                return rows.Select(x => new RecentSaleItem
                {
                    SaleId = x.Id,
                    SaleCode = x.Code ?? string.Empty,
                    CreatedAtMs = x.CreatedAt,
                    TotalMinor = x.Total,
                    Kind = x.Kind,
                    RelatedSaleId = x.RelatedSaleId,
                    VoidedBySaleId = x.VoidedBySaleId
                }).ToList();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<SaleDetailResult> GetSaleDetailsAsync(long saleId)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var sale = await _sales.GetByIdAsync(saleId).ConfigureAwait(false);
                if (sale == null)
                    return null;
                var lines = await _sales.GetLinesBySaleIdAsync(saleId).ConfigureAwait(false);
                return new SaleDetailResult { Sale = sale, Lines = lines };
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PosPrintResult> PrintReceiptBySaleIdAsync(long saleId, bool use42)
        {
            var saved = await ReadSavedReceiptAsync(saleId, use42).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(saved.Text))
                throw new InvalidOperationException(PosLocalization.T("pos.status.receiptUnavailable"));
            return await PrintReceiptTextAsync(saved.Text, use42, "SALE_" + saved.Code, explicitUserAction: true).ConfigureAwait(false);
        }

        public async Task<string> GetReceiptPreviewBySaleIdAsync(long saleId, bool use42)
        {
            return (await ReadSavedReceiptAsync(saleId, use42).ConfigureAwait(false)).Text;
        }

        private async Task<(string Text, string Code)> ReadSavedReceiptAsync(long saleId, bool use42)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var sale = await _sales.GetByIdAsync(saleId).ConfigureAwait(false);
                if (sale == null) return (string.Empty, string.Empty);
                var lines = await _sales.GetLinesBySaleIdAsync(saleId).ConfigureAwait(false);
                var completed = new SaleCompleted(sale, lines);
                var shop = await GetReceiptShopInfoNoLockAsync(sale).ConfigureAwait(false);
                var text = sale.Kind == (int)SaleKind.Refund
                    ? BuildRefundReceiptPreview(completed, use42, shop)
                    : BuildReceiptPreview(completed, use42, shop);
                return (text, sale.Code);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<string> GetLastReceiptPreviewAsync(bool use42)
        {
            return (await ReadLastReceiptAsync(use42).ConfigureAwait(false)).Text;
        }

        internal async Task<(string Text, string Code)> ReadLastReceiptAsync(bool use42)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_lastCompletedSale == null)
                    return (string.Empty, string.Empty);
                var shop = await GetReceiptShopInfoNoLockAsync(_lastCompletedSale.Sale).ConfigureAwait(false);
                return (BuildReceiptPreview(_lastCompletedSale, use42, shop), _lastCompletedSale.Sale.Code);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<ReceiptShopInfo> GetShopInfoAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await GetShopInfoNoLockAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<ReceiptShopInfo> GetShopInfoNoLockAsync()
        {
            var officialSnapshot = await _officialShopSnapshots.GetAsync().ConfigureAwait(false);
            if (officialSnapshot.HasOfficialData)
            {
                return officialSnapshot.ToReceiptShopInfo();
            }

            var fields = await _settings.GetStringsAsync(new[] { KeyShopName, KeyShopAddress, KeyShopCity,
                KeyShopRut, KeyShopPhone, KeyShopFooter }).ConfigureAwait(false);
            fields.TryGetValue(KeyShopName, out var name);
            fields.TryGetValue(KeyShopAddress, out var address);
            fields.TryGetValue(KeyShopCity, out var city);
            fields.TryGetValue(KeyShopRut, out var rut);
            fields.TryGetValue(KeyShopPhone, out var phone);
            fields.TryGetValue(KeyShopFooter, out var footer);
            return new ReceiptShopInfo
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Win7 POS Store" : name.Trim(),
                Address = address?.Trim() ?? "",
                City = city?.Trim() ?? "",
                Rut = rut?.Trim() ?? "",
                Phone = phone?.Trim() ?? "",
                Footer = string.IsNullOrWhiteSpace(footer) ? PosLocalization.T("receipt.thanks") : footer.Trim()
            };
        }

        private async Task<ReceiptShopInfo> GetReceiptShopInfoNoLockAsync(Sale sale)
        {
            var snapshot = TryDeserializeReceiptShopSnapshot(sale?.ReceiptShopSnapshotJson);
            return snapshot ?? await GetShopInfoNoLockAsync().ConfigureAwait(false);
        }

        private static ReceiptShopInfo FreezeReceiptShopInfo(ReceiptShopInfo source)
        {
            source = source ?? new ReceiptShopInfo();
            ReceiptShopMetadataPolicy.EnsureValidReceiptShop(source);
            var frozen = new ReceiptShopInfo
            {
                Name = source.Name,
                Address = source.Address,
                BusinessGiro = source.BusinessGiro,
                City = source.City,
                LegalRepresentativeRut = source.LegalRepresentativeRut,
                Rut = source.Rut,
                Phone = source.Phone,
                Footer = source.Footer,
                ShopCode = source.ShopCode,
                ShopStatus = source.ShopStatus,
                Source = source.Source,
                SyncedAtUtc = source.SyncedAtUtc
            };
            ReceiptShopMetadataPolicy.EnsureValidReceiptShop(frozen);
            return frozen;
        }

        private static string SerializeReceiptShopSnapshot(ReceiptShopInfo shop)
        {
            ReceiptShopMetadataPolicy.EnsureValidReceiptShop(shop);
            using (var stream = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(ReceiptShopInfo)).WriteObject(stream, shop);
                var serialized = Encoding.UTF8.GetString(stream.ToArray());
                ReceiptDocumentPolicy.EnsureValidSnapshotJson(serialized);
                return serialized;
            }
        }

        private static ReceiptShopInfo TryDeserializeReceiptShopSnapshot(string serialized)
        {
            if (string.IsNullOrWhiteSpace(serialized))
                return null;

            ReceiptDocumentPolicy.EnsureValidSnapshotJson(serialized);
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(serialized)))
            {
                var shop = new DataContractJsonSerializer(typeof(ReceiptShopInfo))
                    .ReadObject(stream) as ReceiptShopInfo;
                if (shop == null)
                    throw new SerializationException("Receipt shop snapshot is invalid.");
                ReceiptShopMetadataPolicy.EnsureValidReceiptShop(shop);
                return shop;
            }
        }

        public async Task<OfficialShopSnapshot> GetOfficialShopSnapshotAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await _officialShopSnapshots.GetAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PosSyncStatusSnapshot> GetPosSyncStatusAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await new PosSyncStatusReader(_factory).ReadAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PosCatalogPullOutcome> RepairCatalogAsync(
            CancellationToken cancellationToken = default(CancellationToken),
            IProgress<PosCatalogPullProgress> progress = null)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                progress?.Report(PosCatalogPullProgress.ForPhase("catalog"));
                var lane = await PosOnlineSyncSignalBus.TriggerAsync(
                    OnlineSyncLane.CatalogDelta,
                    OnlineSyncLaneTrigger.AdministratorRepair,
                    cancellationToken).ConfigureAwait(false);
                var saleSafe = await PosCatalogPullService
                    .IsCatalogSaleSafeAsync(_factory).ConfigureAwait(false);
                return lane.Success && !lane.CatalogHasMore && saleSafe
                    ? PosCatalogPullOutcome.CompletedOk(
                        lane.CatalogPagesProcessed,
                        productsApplied: lane.CatalogRowsApplied)
                    : PosCatalogPullOutcome.Failure(
                        lane.Code,
                        lane.AuthenticationDenied,
                        lane.CatalogHasMore,
                        lane.CatalogPagesProcessed,
                        productsApplied: lane.CatalogRowsApplied);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<int> GetFiscalBoletaNumberAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var v = await _settings.GetIntAsync(KeyFiscalBoletaNumber).ConfigureAwait(false);
                return v ?? 0;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<int> ReserveFiscalBoletaNumberAsync(int requestedNumber)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await _settings
                    .ReserveMonotonicIntAsync(KeyFiscalBoletaNumber, requestedNumber)
                    .ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PosPrintResult> PrintReceiptTextAsync(
            string receiptText,
            bool use42,
            string fileTag,
            bool isFiscalPrint = false,
            bool automaticAfterSale = false,
            bool explicitUserAction = false)
        {
            PrinterHardwareSafety.DemandHardwareOutputAllowed();
            if (string.IsNullOrWhiteSpace(receiptText))
                throw new InvalidOperationException(PosLocalization.T("printer.receiptTextEmpty"));
            // Queue discovery and the physical spooler operation stay outside the
            // POS gate: a driver stall must not serialize the rest of the POS.
            var installedPrinters = await GetInstalledPrintersAsync().ConfigureAwait(false);
            ReceiptPrintRequest printRequest;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                printRequest = await CreateReceiptPrintRequestNoLockAsync(
                    receiptText,
                    use42,
                    fileTag,
                    isFiscalPrint,
                    automaticAfterSale,
                    explicitUserAction,
                    installedPrinters).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }

            await _receiptPrinter.PrintAsync(printRequest.ReceiptText, printRequest.Options).ConfigureAwait(false);
            return PosPrintResult.Queued(printRequest.Options.PrinterName);
        }

        public async Task<PosWorkflowSnapshot> GetSnapshotAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(false).ConfigureAwait(false);
                    var details = await ReadCartDetailsAsync().ConfigureAwait(false);
                    var toRemove = new List<string>();
                    foreach (var x in _session.Lines)
                    {
                        if (DiscountKeys.IsDiscount(x.Barcode ?? "")) continue;
                        if ((x.Barcode ?? "").StartsWith("MANUAL:", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!details.TryGetValue(x.Barcode, out var product) || !product.IsActive)
                            toRemove.Add(x.Barcode ?? "");
                    }
                    foreach (var b in toRemove)
                        _session.RemoveLine(b);
                    InvalidatePendingSaleAttemptIfCartChanged();
                    var status = toRemove.Count > 0 ? "Prodotto rimosso dal carrello: non più presente nel database." : string.Empty;
                    return await BuildSnapshotAsync(status, details).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PosWorkflowSnapshot> ClearCartAsync()
        {
            DemandHistoricalCartAvailable();
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    _session.Clear();
                    _recoveredHoldId = null;
                    _recoveredHoldSaleCode = null;
                    InvalidatePendingSaleAttemptIfCartChanged();
                    return await BuildSnapshotAsync(PosLocalization.T("pos.status.cartCleared"));
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<SuspendCartResult> SuspendCartAsync()
        {
            DemandHistoricalCartAvailable();
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    if (_session.Lines.Count == 0)
                        return new SuspendCartResult { Success = false, Message = PosLocalization.T("pos.status.cartEmpty") };

                    var lines = _session.Lines.Select(x => new Data.Repositories.HeldCartLineRow
                    {
                        ProductId = x.ProductId,
                        Barcode = x.Barcode ?? string.Empty,
                        Name = x.Name ?? string.Empty,
                        UnitPrice = x.UnitPrice,
                        Qty = x.Quantity
                    }).ToList();

                    var now = _utcNow();
                    var createdAtMs = now.ToUnixTimeMilliseconds();
                    var holdId = _recoveredHoldId ?? HeldCartRepository.NewHoldId(now);
                    var total = _session.Total;

                    await _heldCarts.CreateHoldAsync(holdId, createdAtMs, total, lines, _recoveredHoldId != null).ConfigureAwait(false);
                    _session.Clear();
                    _recoveredHoldId = null;
                    _recoveredHoldSaleCode = null;
                    InvalidatePendingSaleAttemptIfCartChanged();

                    return new SuspendCartResult { Success = true, HoldId = holdId, Message = PosLocalization.T("pos.status.cartSuspended") };
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<T> RunHeldReadAsync<T>(Func<Task<T>> read)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try { return await Task.Run(read).ConfigureAwait(false); }
            finally { _gate.Release(); }
        }
        public async Task<IReadOnlyList<HeldCartItem>> GetHeldCartsAsync()
        {
            var rows = await RunHeldReadAsync(() => _heldCarts.ListHoldsAsync()).ConfigureAwait(false);
            return rows.Select(x => new HeldCartItem
            {
                HoldId = x.HoldId,
                CreatedAtMs = x.CreatedAtMs,
                TotalMinor = x.TotalMinor,
                TimeText = FormatHoldTime(x.CreatedAtMs)
            }).ToList();
        }

        /// <summary>Read-only preview of held cart lines (does not recover or delete).</summary>
        public async Task<IReadOnlyList<HoldLineDisplay>> PeekHeldCartLinesAsync(string holdId)
        {
            if (string.IsNullOrEmpty(holdId)) return Array.Empty<HoldLineDisplay>();
            var lines = await RunHeldReadAsync(() => _heldCarts.LoadHoldLinesAsync(holdId)).ConfigureAwait(false);
            return lines.Select(x => new HoldLineDisplay
            {
                Barcode = x.Barcode ?? string.Empty,
                Name = x.Name ?? string.Empty,
                UnitPrice = x.UnitPrice,
                Qty = x.Qty
            }).ToList();
        }

        public async Task DeleteHeldCartAsync(string holdId)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (string.Equals(_recoveredHoldId, holdId, StringComparison.Ordinal))
                    throw new InvalidOperationException(PosLocalization.T("heldCarts.activeCart"));
                await Task.Run(() => _heldCarts.DeleteHoldAsync(holdId)).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }

        public async Task<PosWorkflowSnapshot> RecoverHeldCartAsync(string holdId)
        {
            DemandHistoricalCartAvailable();
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                DemandHistoricalCartAvailable();
                // One worker at a time: acquire the workflow gate before scheduling SQLite work.
                return await Task.Run(async () =>
                {
                    await ReconcilePendingSaleBeforeCartChangeNoLockAsync(true).ConfigureAwait(false);
                    if (_session.Lines.Count != 0)
                    {
                        if (string.Equals(_recoveredHoldId, holdId, StringComparison.Ordinal))
                            return await BuildSnapshotAsync(string.Empty).ConfigureAwait(false);
                        throw new InvalidOperationException(PosLocalization.T("heldCarts.activeCart"));
                    }
                    var lines = await _heldCarts.LoadHoldLinesAsync(holdId).ConfigureAwait(false);
                    if (lines.Count == 0)
                        return await BuildSnapshotAsync(PosLocalization.T("pos.status.heldCartEmpty"));

                    var products = await _products.GetByBarcodesAsync(lines
                        .Where(x => !DiscountKeys.IsReservedPrefix(x.Barcode)).Select(x => x.Barcode)).ConfigureAwait(false);
                    foreach (var line in lines.Where(x => !DiscountKeys.IsReservedPrefix(x.Barcode)))
                    {
                        if (!products.TryGetValue(line.Barcode, out var product) ||
                            (line.ProductId.HasValue && product.Id != line.ProductId.Value))
                            throw new InvalidOperationException(PosLocalization.T("heldCarts.productUnavailable"));
                        line.ProductId = product.Id;
                    }
                    var restored = lines.Select(x => new RestoredLine
                    {
                        ProductId = x.ProductId,
                        Barcode = x.Barcode,
                        Name = x.Name,
                        UnitPrice = x.UnitPrice,
                        Quantity = x.Qty
                    }).ToList();

                    var code = await _heldCarts.ClaimAsync(holdId).ConfigureAwait(false);
                    try
                    {
                        _session.ReplaceWithLines(restored);
                        var snapshot = await BuildSnapshotAsync(PosLocalization.T("pos.status.cartRecovered"));
                        _recoveredHoldId = holdId;
                        _recoveredHoldSaleCode = code;
                        _pendingSaleAttempt = null;
                        return snapshot;
                    }
                    catch { _session.Clear(); throw; }
                }).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private static string FormatHoldTime(long ms)
        {
            var dt = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            return dt.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        }

        private async Task EnsureDemoProductsAsync()
        {
            if (!_options.IsDemo)
            {
                _logger.LogInfo("POS demo seed skipped: IsDemo=false");
                return;
            }

            var existing = await _products.ListAllAsync().ConfigureAwait(false);
            if (existing.Count > 0)
            {
                _logger.LogInfo("POS demo seed skipped: products already exist");
                return;
            }

            var demo = new[]
            {
                new Product { Barcode = "1234567890123", Name = "Coca Cola 500ml", UnitPrice = 1000 },
                new Product { Barcode = "9876543210000", Name = "Water 500ml", UnitPrice = 700 },
                new Product { Barcode = "1111111111111", Name = "Snack Bar", UnitPrice = 250 }
            };

            foreach (var item in demo)
                await _products.UpsertAsync(
                    item,
                    ProductWriteOrigin.TestFixture).ConfigureAwait(false);
            _logger.LogInfo("POS demo seed inserted: " + demo.Length);
        }

        private async Task<Dictionary<string, ProductDetailsRow>> ReadCartDetailsAsync()
        {
            var rows = await _products.ListDetailsByBarcodesAsync(_session.Lines
                .Where(x => !DiscountKeys.IsEconomicAdjustment(x.Barcode) &&
                    !x.Barcode.StartsWith(DiscountKeys.ManualPrefix, StringComparison.Ordinal))
                .Select(x => x.Barcode)).ConfigureAwait(false);
            return rows.ToDictionary(x => x.Barcode, StringComparer.Ordinal);
        }

        private async Task<PosWorkflowSnapshot> BuildSnapshotAsync(string status, Dictionary<string, ProductDetailsRow> detailsByBarcode = null)
        {
            using (PosScanMeasurement.Measure("snapshot_query_map"))
                detailsByBarcode = detailsByBarcode ?? await ReadCartDetailsAsync().ConfigureAwait(false);
            using var projection = PosScanMeasurement.Measure("snapshot_projection");
            var discountByBarcode = _session.Lines.Where(x => DiscountKeys.IsLineDiscount(x.Barcode))
                .GroupBy(x => DiscountKeys.LineDiscountTarget(x.Barcode), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var lines = new List<PosCartLine>();
            foreach (var x in _session.Lines)
            {
                decimal stockQty = 0;
                long discountAmountMinor = 0;
                int discountPercent = 0;
                if (!DiscountKeys.IsDiscount(x.Barcode ?? "") && !(x.Barcode ?? "").StartsWith("MANUAL:", StringComparison.OrdinalIgnoreCase))
                {
                    if (detailsByBarcode.TryGetValue(x.Barcode, out var details)) stockQty = details.StockQty;
                }
                if (!DiscountKeys.IsDiscount(x.Barcode ?? ""))
                {
                    if (discountByBarcode.TryGetValue(x.Barcode, out var discLine))
                    {
                        discountAmountMinor = discLine.LineTotal < 0 ? -discLine.LineTotal : 0;
                        var (_, pct) = DiscountKeys.ParseLinePct(discLine.Barcode ?? "");
                        discountPercent = pct ?? (x.LineTotal > 0 ? (int)Math.Round(discountAmountMinor * 100m / x.LineTotal, MidpointRounding.AwayFromZero) : 0);
                    }
                }
                lines.Add(new PosCartLine
                {
                    LineKey = x.LineKey,
                    Barcode = x.Barcode ?? "",
                    Name = x.Name ?? "",
                    Quantity = x.Quantity,
                    UnitPrice = x.UnitPrice,
                    LineTotal = x.LineTotal,
                    StockQty = stockQty,
                    DiscountAmountMinor = discountAmountMinor,
                    DiscountPercent = discountPercent
                });
            }

            long subtotalBeforeDiscounts = 0;
            foreach (var x in _session.Lines)
            {
                if (!DiscountKeys.IsDiscount(x.Barcode ?? ""))
                    subtotalBeforeDiscounts = checked(subtotalBeforeDiscounts + x.LineTotal);
            }

            return new PosWorkflowSnapshot
            {
                Revision = checked(++_snapshotRevision),
                Lines = lines,
                Subtotal = subtotalBeforeDiscounts,
                Total = _session.Total,
                Status = status ?? string.Empty
            };
        }

        private static string BuildReceiptPreview(SaleCompleted completed, bool use42, ReceiptShopInfo shop = null)
        {
            if (completed == null) throw new ArgumentNullException(nameof(completed));
            return PosReceiptTextRenderer.BuildReceipt(
                completed.Sale,
                completed.Lines,
                use42,
                shop);
        }

        private static string BuildRefundReceiptPreview(SaleCompleted completed, bool use42, ReceiptShopInfo shop = null)
        {
            return BuildReceiptPreview(completed, use42, shop);
        }

        private void QueueSalesOutboxSyncNoThrow()
        {
            if (App.IsSafeStart) return;
            PosOnlineSyncSignalBus.Signal(
                OnlineSyncLane.SalesOutbox,
                OnlineSyncLaneTrigger.LocalCommit);
        }

        private async Task<PosPrinterSettings> ReadPrinterSettingsNoLockAsync()
        {
            var model = await new HardwareSettingsRepository(_settings).LoadAsync().ConfigureAwait(false);
            return PosPrinterSettings.FromHardwareSettings(model);
        }
        private async Task<ReceiptPrintRequest> CreateReceiptPrintRequestNoLockAsync(
            string receiptText,
            bool use42,
            string fileTag,
            bool isFiscalPrint = false,
            bool automaticAfterSale = false,
            bool explicitUserAction = false,
            IReadOnlyList<InstalledPrinterInfo> installedPrinters = null)
        {
            var text = receiptText ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException(PosLocalization.T("printer.receiptTextEmpty"));

            var printer = await ReadPrinterSettingsNoLockAsync().ConfigureAwait(false);
            var resolvedPrinter = ResolveReceiptPrinterOrThrow(
                printer,
                installedPrinters,
                automaticAfterSale,
                explicitUserAction);
            return new ReceiptPrintRequest
            {
                ReceiptText = text,
                Options = new ReceiptPrintOptions
                {
                    PrinterName = resolvedPrinter.Name,
                    Copies = ReceiptPrintOptions.IsValidCopyCount(printer.Copies)
                        ? printer.Copies
                        : ReceiptPrintOptions.MinimumCopies,
                    CharactersPerLine = use42 ? 42 : 32,
                    SaleCodeForBarcode = ExtractSaleCodeForBarcode(fileTag),
                    UseReceiptHeaderStyle = !isFiscalPrint
                }
            };
        }

        public async Task OpenCashDrawerAsync()
        {
            PrinterHardwareSafety.DemandHardwareOutputAllowed();
            // Refresh/cache the inventory before taking _gate so a slow spooler
            // cannot hold the POS operation lock for the discovery timeout.
            var installedPrinters = await GetInstalledPrintersAsync().ConfigureAwait(false);
            ReceiptPrintOptions drawerOptions = null;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var printer = await ReadPrinterSettingsNoLockAsync().ConfigureAwait(false);
                if (!printer.CashDrawerEnabled) return;
                if (!string.Equals(printer.CashDrawerMode, CashDrawerModePrinterKick, StringComparison.OrdinalIgnoreCase)) return;
                if (!WindowsSpoolerReceiptPrinter.IsCashDrawerCommandValid(printer.CashDrawerCommand))
                    throw new InvalidOperationException(PosLocalization.T("printer.testInvalidCommand"));
                var drawerPrinter = ResolveCashDrawerPrinterOrThrow(printer, installedPrinters);
                drawerOptions = new ReceiptPrintOptions
                {
                    PrinterName = drawerPrinter.Name,
                    CashDrawerCommand = printer.CashDrawerCommand ?? string.Empty
                };
            }
            finally
            {
                _gate.Release();
            }

            if (drawerOptions != null)
                await _receiptPrinter.OpenCashDrawerAsync(drawerOptions).ConfigureAwait(false);
        }

        /// <summary>Testa il cassetto portamonete con i parametri forniti (senza salvare in impostazioni). Non usa fallback sulla stampante predefinita.</summary>
        public async Task TestCashDrawerAsync(string printerName, string cashDrawerCommand, Action demandPermission = null)
        {
            DemandHardwareTestPermission(demandPermission);
            PrinterHardwareSafety.DemandHardwareOutputAllowed();
            var installedPrinters = await GetInstalledPrintersAsync().ConfigureAwait(false);
            var resolvedPrinter = ResolvePrinterNameOrThrow(
                printerName,
                installedPrinters,
                allowWindowsDefault: false,
                allowVirtualPrinters: false,
                requirePhysicalOutput: true);
            var rawCommand = cashDrawerCommand ?? string.Empty;
            if (!WindowsSpoolerReceiptPrinter.IsCashDrawerCommandValid(rawCommand))
                throw new InvalidOperationException(PosLocalization.T("printer.testInvalidCommand"));
            var cmd = rawCommand.Trim();

            DemandHardwareTestPermission(demandPermission);
            PrinterHardwareSafety.DemandHardwareOutputAllowed();
            await _receiptPrinter.OpenCashDrawerAsync(new ReceiptPrintOptions
            {
                PrinterName = resolvedPrinter.Name,
                CashDrawerCommand = cmd
            }).ConfigureAwait(false);
        }

        private static void DemandHardwareTestPermission(Action demandPermission)
        {
            if (demandPermission == null)
                throw new InvalidOperationException(PosLocalization.T("common.userPermissionDenied"));
            demandPermission();
        }

        private static InstalledPrinterInfo ResolveReceiptPrinterOrThrow(
            PosPrinterSettings settings,
            IReadOnlyList<InstalledPrinterInfo> installedPrinters,
            bool automaticAfterSale,
            bool explicitUserAction)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));
            if (!settings.ReceiptEnabled)
                throw new InvalidOperationException(PosLocalization.T("printer.receiptDisabledSaleSaved"));

            return ResolvePrinterNameOrThrow(
                settings.PrinterName,
                installedPrinters,
                settings.AllowWindowsDefault,
                settings.AllowVirtualPrinters,
                requirePhysicalOutput: automaticAfterSale && !explicitUserAction);
        }

        private static InstalledPrinterInfo ResolveCashDrawerPrinterOrThrow(
            PosPrinterSettings settings,
            IReadOnlyList<InstalledPrinterInfo> installedPrinters)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));

            var printerName = string.IsNullOrWhiteSpace(settings.CashDrawerPrinterName)
                ? settings.PrinterName
                : settings.CashDrawerPrinterName;

            return ResolvePrinterNameOrThrow(
                printerName,
                installedPrinters,
                allowWindowsDefault: false,
                allowVirtualPrinters: false,
                requirePhysicalOutput: true);
        }

        private static InstalledPrinterInfo ResolvePrinterNameOrThrow(
            string printerName,
            IReadOnlyList<InstalledPrinterInfo> installedPrinters,
            bool allowWindowsDefault,
            bool allowVirtualPrinters,
            bool requirePhysicalOutput)
        {
            var requestedName = (printerName ?? string.Empty).Trim();
            var usingWindowsDefault = false;

            if (requestedName.Length == 0)
            {
                if (!allowWindowsDefault)
                    throw new InvalidOperationException(PosLocalization.T("printer.saleSavedPrinterNotConfigured"));

                var defaultPrinter = (installedPrinters ?? Array.Empty<InstalledPrinterInfo>())
                    .FirstOrDefault(x => x != null && x.IsDefault);
                requestedName = defaultPrinter == null ? string.Empty : (defaultPrinter.Name ?? string.Empty).Trim();
                usingWindowsDefault = true;
            }

            if (requestedName.Length == 0)
                throw new InvalidOperationException(PosLocalization.T("printer.saleSavedPrinterNotConfigured"));

            var resolved = (installedPrinters ?? Array.Empty<InstalledPrinterInfo>())
                .FirstOrDefault(x => x != null && string.Equals(
                    x.Name,
                    requestedName,
                    StringComparison.OrdinalIgnoreCase));
            if (resolved == null)
            {
                throw new InvalidOperationException(PosLocalization.Current.Format(
                    "printer.saleSavedPrinterUnavailable",
                    requestedName));
            }

            if (!resolved.IsAvailable || resolved.IsOffline || resolved.IsPaused)
            {
                throw new InvalidOperationException(PosLocalization.Current.Format(
                    "printer.saleSavedPrinterUnavailable",
                    resolved.Name));
            }

            if (!resolved.IsInventoryFresh)
            {
                throw new InvalidOperationException(PosLocalization.Current.Format(
                    "printer.saleSavedPrinterUnavailable",
                    resolved.Name));
            }

            if (usingWindowsDefault && !allowWindowsDefault)
                throw new InvalidOperationException(PosLocalization.T("printer.saleSavedPrinterNotConfigured"));

            if (!resolved.IsPhysical && (requirePhysicalOutput || !allowVirtualPrinters))
            {
                throw new InvalidOperationException(PosLocalization.Current.Format(
                    "printer.saleSavedVirtualPrinterBlocked",
                    resolved.Name));
            }

            return resolved;
        }

        private static string BuildPrinterTestReceipt(
            ReceiptShopInfo shop,
            bool use42,
            DateTimeOffset createdAt)
        {
            var sale = new Sale
            {
                ClientSaleId = "TEST-NO-SALE",
                Code = "TEST-NO-SALE",
                CreatedAt = createdAt.ToUnixTimeMilliseconds(),
                Total = 14691,
                PaidCash = 7000,
                PaidCard = 7691,
                Change = 0,
                SyncStatus = "test_only"
            };
            var lines = new List<SaleLine>
            {
                new SaleLine
                {
                    Barcode = "TEST-CAFFE",
                    Name = "Caffè più qualità - información",
                    Quantity = 2,
                    UnitPrice = 6173,
                    LineTotal = 12346
                },
                new SaleLine
                {
                    Barcode = "TEST-PINGUINO",
                    Name = "Confezione città pingüino niño",
                    Quantity = 1,
                    UnitPrice = 2345,
                    LineTotal = 2345
                }
            };
            var preview = BuildReceiptPreview(new SaleCompleted(sale, lines), use42, shop);
            var marker = WrapPrinterTestLine(
                PosLocalization.T("printer.testReceiptMarker"),
                use42 ? 42 : 32);
            return preview + Environment.NewLine + marker;
        }

        private static string WrapPrinterTestLine(string text, int width)
        {
            return string.Join(
                Environment.NewLine,
                ReceiptTextLayout.WrapText(text, width));
        }

        private static string ExtractSaleCodeForBarcode(string fileTag)
        {
            var tag = (fileTag ?? string.Empty).Trim();
            foreach (var prefix in new[] { "SALE_", "REFUND_", "FISCAL_", "LAST_" })
            {
                if (tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var candidate = tag.Substring(prefix.Length).Trim();
                    return LooksLikeSaleCode(candidate) ? candidate : string.Empty;
                }
            }

            return LooksLikeSaleCode(tag) ? tag : string.Empty;
        }

        private static bool LooksLikeSaleCode(string value)
        {
            var normalized = (value ?? string.Empty).Trim();
            if (normalized.Length < 2)
            {
                return false;
            }

            var first = char.ToUpperInvariant(normalized[0]);
            if (first != 'V' && first != 'R') return false;
            // Base36 timestamps and suffixes can both consist entirely of letters.
            return normalized.Skip(1).Any(char.IsDigit) ||
                   (normalized.Length == 12 && normalized.Skip(1).All(c => c >= 'A' && c <= 'Z'));
        }

        private static string EscapeCsv(string value)
        {
            return (value ?? string.Empty).Replace(";", ",");
        }

        private sealed class ReceiptPrintRequest
        {
            public string ReceiptText { get; set; }
            public ReceiptPrintOptions Options { get; set; }
        }

        private sealed class PendingSaleAttempt
        {
            private readonly IReadOnlyList<PendingSaleLineIdentity> _lines;
            private readonly long _paidCard;
            private readonly long _paidCash;
            private readonly long _change;
            private readonly long _total;

            public PendingSaleAttempt(
                Sale sale,
                IReadOnlyList<SaleLine> lines,
                SaleAuthorizationCommitGuard authorizationCommitGuard)
            {
                if (sale == null)
                    throw new ArgumentNullException(nameof(sale));
                if (lines == null)
                    throw new ArgumentNullException(nameof(lines));
                if (authorizationCommitGuard == null)
                {
                    throw new ArgumentNullException(
                        nameof(authorizationCommitGuard));
                }
                Code = sale.Code ?? string.Empty;
                CreatedAt = sale.CreatedAt;
                AuthorizationEpoch =
                    authorizationCommitGuard.AuthorizationEpoch;
                GenerationFingerprint =
                    authorizationCommitGuard.GenerationFingerprint;
                GenerationId =
                    authorizationCommitGuard.GenerationId;
                OperatorId =
                    authorizationCommitGuard.OperatorId;
                ShopCode = authorizationCommitGuard.ShopCode;
                ShopDeviceId =
                    authorizationCommitGuard.ShopDeviceId;
                ShopId = authorizationCommitGuard.ShopId;
                StaffCredentialVersion =
                    authorizationCommitGuard.StaffCredentialVersion;
                StaffId = authorizationCommitGuard.StaffId;
                ReceiptShopSnapshotJson =
                    sale.ReceiptShopSnapshotJson ?? string.Empty;
                _total = sale.Total;
                _paidCash = sale.PaidCash;
                _paidCard = sale.PaidCard;
                _change = sale.Change;
                _lines = lines.Select(
                        line => new PendingSaleLineIdentity(line))
                    .ToList();
            }

            public string Code { get; }
            public long CreatedAt { get; }
            public long AuthorizationEpoch { get; }
            public string GenerationFingerprint { get; }
            public string GenerationId { get; }
            public int OperatorId { get; }
            public string ReceiptShopSnapshotJson { get; }
            public string ShopCode { get; }
            public string ShopDeviceId { get; }
            public string ShopId { get; }
            public int StaffCredentialVersion { get; }
            public string StaffId { get; }

            public void ApplyIdentity(Sale sale)
            {
                if (sale == null)
                    throw new ArgumentNullException(nameof(sale));
                sale.Code = Code;
                sale.CreatedAt = CreatedAt;
                sale.OperatorId = OperatorId;
                sale.ReceiptShopSnapshotJson =
                    ReceiptShopSnapshotJson;
            }

            public bool MatchesContent(
                Sale sale,
                IReadOnlyList<SaleLine> lines)
            {
                if (sale == null ||
                    lines == null ||
                    sale.Total != _total ||
                    sale.PaidCash != _paidCash ||
                    sale.PaidCard != _paidCard ||
                    sale.Change != _change ||
                    lines.Count != _lines.Count)
                {
                    return false;
                }
                for (var index = 0; index < lines.Count; index++)
                {
                    if (!_lines[index].Matches(lines[index]))
                        return false;
                }
                return true;
            }

            public bool MatchesCart(IReadOnlyList<PosLine> lines)
            {
                if (lines == null || lines.Count != _lines.Count)
                    return false;

                for (var index = 0; index < lines.Count; index++)
                {
                    if (!_lines[index].Matches(lines[index]))
                        return false;
                }

                return true;
            }

            public bool MatchesAuthority(
                SaleAuthorizationCommitGuard authorizationCommitGuard)
            {
                return authorizationCommitGuard != null &&
                    AuthorizationEpoch ==
                        authorizationCommitGuard.AuthorizationEpoch &&
                    OperatorId ==
                        authorizationCommitGuard.OperatorId &&
                    StaffCredentialVersion ==
                        authorizationCommitGuard
                            .StaffCredentialVersion &&
                    string.Equals(
                        GenerationFingerprint,
                        authorizationCommitGuard
                            .GenerationFingerprint,
                        StringComparison.Ordinal) &&
                    string.Equals(
                        GenerationId,
                        authorizationCommitGuard.GenerationId,
                        StringComparison.Ordinal) &&
                    string.Equals(
                        ShopCode,
                        authorizationCommitGuard.ShopCode,
                        StringComparison.Ordinal) &&
                    string.Equals(
                        ShopDeviceId,
                        authorizationCommitGuard.ShopDeviceId,
                        StringComparison.Ordinal) &&
                    string.Equals(
                        ShopId,
                        authorizationCommitGuard.ShopId,
                        StringComparison.Ordinal) &&
                    string.Equals(
                        StaffId,
                        authorizationCommitGuard.StaffId,
                        StringComparison.Ordinal);
            }
        }

        private sealed class PendingSaleLineIdentity
        {
            private readonly string _barcode;
            private readonly long _lineTotal;
            private readonly string _name;
            private readonly long? _productId;
            private readonly int _quantity;
            private readonly long? _relatedOriginalLineId;
            private readonly long _unitPrice;

            public PendingSaleLineIdentity(SaleLine line)
            {
                if (line == null)
                    throw new ArgumentNullException(nameof(line));
                _productId = line.ProductId;
                _barcode = line.Barcode ?? string.Empty;
                _name = line.Name ?? string.Empty;
                _quantity = line.Quantity;
                _unitPrice = line.UnitPrice;
                _lineTotal = line.LineTotal;
                _relatedOriginalLineId =
                    line.RelatedOriginalLineId;
            }

            public bool Matches(SaleLine line)
            {
                return line != null &&
                    line.ProductId == _productId &&
                    string.Equals(
                        line.Barcode ?? string.Empty,
                        _barcode,
                        StringComparison.Ordinal) &&
                    string.Equals(
                        line.Name ?? string.Empty,
                        _name,
                        StringComparison.Ordinal) &&
                    line.Quantity == _quantity &&
                    line.UnitPrice == _unitPrice &&
                    line.LineTotal == _lineTotal &&
                    line.RelatedOriginalLineId ==
                        _relatedOriginalLineId;
            }

            public bool Matches(PosLine line)
            {
                return line != null &&
                    line.ProductId == _productId &&
                    string.Equals(
                        line.Barcode ?? string.Empty,
                        _barcode,
                        StringComparison.Ordinal) &&
                    string.Equals(
                        line.Name ?? string.Empty,
                        _name,
                        StringComparison.Ordinal) &&
                    line.Quantity == _quantity &&
                    line.UnitPrice == _unitPrice &&
                    line.LineTotal == _lineTotal &&
                    !_relatedOriginalLineId.HasValue;
            }
        }
    }

    public sealed class RefundPreviewModel
    {
        public long OriginalSaleId { get; set; }
        public string OriginalSaleCode { get; set; } = string.Empty;
        public long OriginalCreatedAtMs { get; set; }
        public long OriginalTotalMinor { get; set; }
        public bool IsAlreadyVoided { get; set; }
        public ReversalEconomicsSnapshot Economics { get; set; }
        public long MaxRefundableMinor { get; set; }
        public List<RefundPreviewLine> Lines { get; set; } = new List<RefundPreviewLine>();
    }

    public sealed class RefundPreviewLine
    {
        public long OriginalLineId { get; set; }
        public long? ProductId { get; set; }
        public string Barcode { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public long UnitPriceMinor { get; set; }
        public int SoldQty { get; set; }
        public int RefundedQty { get; set; }
        public int RemainingQty { get; set; }
        public int QtyToRefund { get; set; }
    }

    public sealed class PosWorkflowSnapshot
    {
        public long Revision { get; set; }
        public List<PosCartLine> Lines { get; set; } = new List<PosCartLine>();
        public long Subtotal { get; set; }
        public long Total { get; set; }
        public string Status { get; set; } = string.Empty;
    }

    public sealed class PosSaleResult
    {
        internal int? OperatorId { get; set; }
        public long SaleId { get; set; }
        public string SaleCode { get; set; } = string.Empty;
        public long TotalMinor { get; set; }
        public long PaidMinor { get; set; }
        public long ChangeMinor { get; set; }
        public long CreatedAtMs { get; set; }
        public string Receipt42 { get; set; } = string.Empty;
        public string Receipt32 { get; set; } = string.Empty;
        public PosWorkflowSnapshot Snapshot { get; set; } = new PosWorkflowSnapshot();
    }

    public sealed class SaleDetailResult
    {
        public Sale Sale { get; set; }
        public IReadOnlyList<SaleLine> Lines { get; set; }
    }

    public sealed class PosPaymentInfo
    {
        public long CashAmountMinor { get; set; }
        public long CardAmountMinor { get; set; }

        public bool IsValid(long totalMinor)
        {
            if (CashAmountMinor < 0 || CardAmountMinor < 0) return false;
            if (CardAmountMinor > Math.Max(0, totalMinor - CashAmountMinor)) return false;
            return CashAmountMinor + CardAmountMinor >= totalMinor;
        }

        public long GetChangeMinor(long totalMinor)
        {
            if (!IsValid(totalMinor)) return 0;
            var balanceAfterCard = Math.Max(0, totalMinor - CardAmountMinor);
            return Math.Max(0, CashAmountMinor - balanceAfterCard);
        }
    }

    public sealed class SuspendCartResult
    {
        public bool Success { get; set; }
        public string HoldId { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    public sealed class HeldCartItem
    {
        public string HoldId { get; set; } = string.Empty;
        public long CreatedAtMs { get; set; }
        public long TotalMinor { get; set; }
        public string TimeText { get; set; } = string.Empty;
    }

    public sealed class HoldLineDisplay
    {
        public string Barcode { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public long UnitPrice { get; set; }
        public int Qty { get; set; }
    }

    public sealed class RecentSaleItem
    {
        public long SaleId { get; set; }
        public string SaleCode { get; set; } = string.Empty;
        public long CreatedAtMs { get; set; }
        public long TotalMinor { get; set; }
        public int Kind { get; set; }
        public long? RelatedSaleId { get; set; }
        public long? VoidedBySaleId { get; set; }
    }

    public sealed class PosCartLine
    {
        public string LineKey { get; set; } = string.Empty;
        public string Barcode { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public long UnitPrice { get; set; }
        public long LineTotal { get; set; }
        public decimal StockQty { get; set; }
        /// <summary>Importo sconto applicato a questa riga (solo righe prodotto con sconto riga).</summary>
        public long DiscountAmountMinor { get; set; }
        /// <summary>Percentuale sconto (es. 58 per -58%). Solo se sconto riga percentuale.</summary>
        public int DiscountPercent { get; set; }
    }

    public sealed class PosPrinterSettings
    {
        public ScannerInputSettings Scanner { get; set; } = new ScannerInputSettings();
        public ReceiptProfile ReceiptProfile { get; set; } = ReceiptProfile.Thermal80mm42col;
        public string CashDrawerPreset { get; set; } = string.Empty;
        public HardwareSettings ToHardwareSettings()
        {
            var preset = CashDrawerPresetPolicy.TryParse(CashDrawerPreset, out var parsed) ? parsed : CashDrawerPresetPolicy.FromLegacyCommand(CashDrawerCommand);
            return new HardwareSettings
            {
                Scanner = Scanner?.Copy(), ReceiptProfile = ReceiptProfile, PrinterName = PrinterName, Copies = Copies,
                ReceiptEnabled = ReceiptEnabled, AutoPrint = AutoPrint, AllowWindowsDefault = AllowWindowsDefault, AllowVirtualPrinters = AllowVirtualPrinters,
                CashDrawerMode = CashDrawerMode, CashDrawerPrinterName = CashDrawerPrinterName, CashDrawerOpenOnCashSale = CashDrawerOpenOnCashSale,
                CashDrawerPreset = preset, CashDrawerCustomCommand = CashDrawerCommand
            };
        }
        public static PosPrinterSettings FromHardwareSettings(HardwareSettings model) => new PosPrinterSettings
        {
            Scanner = model.Scanner.Copy(), ReceiptProfile = model.ReceiptProfile, PrinterName = model.PrinterName, Copies = model.Copies,
            ReceiptEnabled = model.ReceiptEnabled, AutoPrint = model.AutoPrint, AllowWindowsDefault = model.AllowWindowsDefault, AllowVirtualPrinters = model.AllowVirtualPrinters,
            CashDrawerMode = model.CashDrawerMode, CashDrawerEnabled = model.CashDrawerMode == "printer_kick", CashDrawerPrinterName = model.CashDrawerPrinterName,
            CashDrawerOpenOnCashSale = model.CashDrawerOpenOnCashSale, CashDrawerPreset = CashDrawerPresetPolicy.Serialize(model.CashDrawerPreset), CashDrawerCommand = model.CashDrawerCommand
        };
        public PosPrinterSettings Copy() { var copy = (PosPrinterSettings)MemberwiseClone(); copy.Scanner = Scanner?.Copy(); return copy; }
        public string PrinterName { get; set; } = string.Empty;
        public int Copies { get; set; } = 1;
        public bool ReceiptEnabled { get; set; }
        public bool AutoPrint { get; set; }
        public bool AllowWindowsDefault { get; set; }
        public bool AllowVirtualPrinters { get; set; }
        /// <summary>Istruzione ESC/POS per aprire cassetto (es. "27,112,0,25,250"). Default: "27,112,0,25,250".</summary>
        public string CashDrawerCommand { get; set; } = "27,112,0,25,250";
        /// <summary>Se true, il pulsante "Apri cassa" è attivo.</summary>
        public bool CashDrawerEnabled { get; set; }
        public string CashDrawerMode { get; set; } = "disabled";
        public string CashDrawerPrinterName { get; set; } = string.Empty;
        public bool CashDrawerOpenOnCashSale { get; set; } = true;
    }
}

using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Win7POS.Core.Online;
using Win7POS.Data;
using Win7POS.Data.Online;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Localization;

namespace Win7POS.Wpf.Pos.Online
{
    public sealed class PosSyncStatusReader
    {
        private const string LastCatalogSyncSettingKey = "pos.catalog.last_sync_at";
        private const string LastCatalogErrorSettingKey = "pos.catalog.last_error";
        private const string LastCatalogErrorAtSettingKey = "pos.catalog.last_error_at";
        private const string LastCatalogErrorStageSettingKey = "pos.catalog.last_error_stage";
        private const string LastCatalogHttpStatusSettingKey = "pos.catalog.last_http_status";
        private const string LastCatalogIncidentIdSettingKey = "pos.catalog.last_incident_id";
        private const string LastCatalogPagesProcessedSettingKey = "pos.catalog.last_pages_processed";
        private const string LastCatalogRowsAppliedSettingKey = "pos.catalog.last_rows_applied";
        private const string LastCatalogRetryableSettingKey = "pos.catalog.last_retryable";
        private const string LastCatalogHasMoreSettingKey = "pos.catalog.last_has_more";
        private const string LastCatalogVersionSettingKey = "pos.catalog.last_catalog_version";
        private const string CatalogBootstrapStatusSettingKey = "pos.catalog.bootstrap_status";
        private const string CatalogSaleSafeAtSettingKey = "pos.catalog.sale_safe_at";
        private const string LastSalesSyncSettingKey = "pos.sales_sync.last_success_at";
        private const string LastSalesErrorSettingKey = "pos.sales_sync.last_error";
        private const string SalesSyncInProgressSettingKey = "pos.sales_sync.in_progress";
        private const string RestoreNeedsReviewSettingKey = "pos.restore.needs_sync_review";
        private const string RestoreLastCompletedAtSettingKey = "pos.restore.last_completed_at";
        private const string RestoreLastPreBackupPathSettingKey = "pos.restore.last_pre_backup_path";
        private const string PolicyContractVersionSettingKey = "pos.policy.contract_version";
        private const string PolicyPaymentMethodsSettingKey = "pos.policy.payment_methods";
        private const string PolicyStaffOfflineMirrorSettingKey = "pos.policy.staff_offline_mirror";
        private const string PolicyTaxStatusSettingKey = "pos.policy.tax_status";
        private const string PolicyWarningSettingKey = "pos.policy.warning";
        private const string CatalogSyncDiagnosticsPrefix = "pos.catalog.sync.";
        private const string ArticleCompletedViewedSettingKey =
            "pos.article_mutation.completed_viewed";

        private readonly SqliteConnectionFactory _factory;
        private readonly PosTrustedDeviceStore _trustedDeviceStore;

        public PosSyncStatusReader(SqliteConnectionFactory factory)
            : this(factory, new PosTrustedDeviceStore())
        {
        }

        internal PosSyncStatusReader(SqliteConnectionFactory factory, PosTrustedDeviceStore trustedDeviceStore)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _trustedDeviceStore = trustedDeviceStore ?? throw new ArgumentNullException(nameof(trustedDeviceStore));
        }

        public async Task<PosSyncStatusSnapshot> ReadAsync(
            bool markArticleCompletionsViewed = false)
        {
            var settings = new SettingsRepository(_factory);
            var sales = new SaleRepository(_factory);
            var outbox = await sales.GetSalesSyncOutboxSummaryAsync().ConfigureAwait(false);
            var catalogOutboxRepository = new CatalogImportOutboxRepository(_factory);
            var catalogOutbox = await catalogOutboxRepository
                .GetSummaryAsync()
                .ConfigureAwait(false);
            var drainNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var salesDrain = await sales.GetSalesSyncDrainStateAsync(drainNow).ConfigureAwait(false);
            var importDrain = await catalogOutboxRepository.GetDrainStateAsync(drainNow).ConfigureAwait(false);
            var articleRepository = new ArticleMutationOutboxRepository(_factory);
            var articleOutbox = await articleRepository.GetSummaryAsync()
                .ConfigureAwait(false);
            var articleDrain = await articleRepository.GetDrainStateAsync()
                .ConfigureAwait(false);
            var productImageDrain = await new ProductImageOperationOutboxRepository(_factory)
                .GetDrainStateAsync(drainNow)
                .ConfigureAwait(false);
            var completedViewedText = await settings.GetStringAsync(
                ArticleCompletedViewedSettingKey).ConfigureAwait(false);
            long completedViewed;
            if (!long.TryParse(
                    completedViewedText,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out completedViewed) ||
                completedViewed < 0)
            {
                completedViewed = 0;
            }
            var articleCompletedSinceLastView = Math.Max(
                0,
                articleOutbox.Completed - completedViewed);
            if (markArticleCompletionsViewed &&
                completedViewed != articleOutbox.Completed)
            {
                await settings.SetStringAsync(
                    ArticleCompletedViewedSettingKey,
                    articleOutbox.Completed.ToString(CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);
            }

            _trustedDeviceStore.TryRead(out var trustedSession);

            var catalogSettings = await settings.GetStringsAsync(new[]
            {
                LastCatalogSyncSettingKey, LastCatalogErrorSettingKey, LastCatalogErrorAtSettingKey,
                LastCatalogErrorStageSettingKey, LastCatalogHttpStatusSettingKey,
                LastCatalogIncidentIdSettingKey, LastCatalogPagesProcessedSettingKey,
                LastCatalogRowsAppliedSettingKey, LastCatalogRetryableSettingKey, LastCatalogHasMoreSettingKey,
                LastCatalogVersionSettingKey, CatalogBootstrapStatusSettingKey, CatalogSaleSafeAtSettingKey,
                CatalogShopStateRepository.LastSyncModeKey, CatalogSyncDiagnosticsPrefix + "last_mode",
                CatalogShopStateRepository.LastSyncCursorKey, CatalogSyncDiagnosticsPrefix + "last_trigger",
                CatalogSyncDiagnosticsPrefix + "last_full_reason",
                CatalogSyncDiagnosticsPrefix + "last_success_at", CatalogSyncDiagnosticsPrefix + "pages",
                CatalogSyncDiagnosticsPrefix + "rows", CatalogSyncDiagnosticsPrefix + "duration_ms",
                CatalogSyncDiagnosticsPrefix + "full_ratio_percent",
                CatalogShopStateRepository.ObservedRevisionKey, CatalogShopStateRepository.CommittedRevisionKey
            }).ConfigureAwait(false);
            string Catalog(string key) => catalogSettings.TryGetValue(key, out var value) ? value : null;
            var lastCatalog = Catalog(LastCatalogSyncSettingKey);
            var lastCatalogError = Catalog(LastCatalogErrorSettingKey);
            var lastCatalogErrorAt = Catalog(LastCatalogErrorAtSettingKey);
            var lastCatalogErrorStage = Catalog(LastCatalogErrorStageSettingKey);
            var lastCatalogHttpStatus = Catalog(LastCatalogHttpStatusSettingKey);
            var lastCatalogIncidentId = Catalog(LastCatalogIncidentIdSettingKey);
            var lastCatalogPagesProcessed = Catalog(LastCatalogPagesProcessedSettingKey);
            var lastCatalogRowsApplied = Catalog(LastCatalogRowsAppliedSettingKey);
            var lastCatalogRetryable = SettingsRepository.ParseBool(Catalog(LastCatalogRetryableSettingKey)) == true;
            var lastCatalogHasMore = SettingsRepository.ParseBool(Catalog(LastCatalogHasMoreSettingKey)) == true;
            var lastCatalogVersion = Catalog(LastCatalogVersionSettingKey);
            var catalogBootstrapStatus = Catalog(CatalogBootstrapStatusSettingKey);
            var catalogSaleSafeAt = Catalog(CatalogSaleSafeAtSettingKey);
            var catalogSyncMode = Catalog(CatalogShopStateRepository.LastSyncModeKey);
            var catalogDiagnosticMode = Catalog(CatalogSyncDiagnosticsPrefix + "last_mode");
            var catalogCursor = Catalog(CatalogShopStateRepository.LastSyncCursorKey);
            var catalogLastTrigger = Catalog(CatalogSyncDiagnosticsPrefix + "last_trigger");
            var catalogLastFullReason = Catalog(CatalogSyncDiagnosticsPrefix + "last_full_reason");
            var catalogLastSuccess = Catalog(CatalogSyncDiagnosticsPrefix + "last_success_at");
            var catalogPages = Catalog(CatalogSyncDiagnosticsPrefix + "pages");
            var catalogRows = Catalog(CatalogSyncDiagnosticsPrefix + "rows");
            var catalogDuration = Catalog(CatalogSyncDiagnosticsPrefix + "duration_ms");
            var catalogFullRatio = Catalog(CatalogSyncDiagnosticsPrefix + "full_ratio_percent");
            var catalogObservedRevision = Catalog(CatalogShopStateRepository.ObservedRevisionKey);
            var catalogCommittedRevision = Catalog(CatalogShopStateRepository.CommittedRevisionKey);
            var catalogState = new CatalogShopStateRepository(_factory);
            var emptyVerified = string.Equals(catalogBootstrapStatus, "empty_verified", StringComparison.Ordinal) &&
                PosOnlineSyncSupervisorHost.TryCreateGeneration(trustedSession, out var emptyGeneration) &&
                await catalogState.IsAuthoritativelyEmptyAsync(emptyGeneration).ConfigureAwait(false);
            var emptyCatalogText = T("history.catalogEmptyVerified");
            var catalogExactness = await catalogState.LoadExactnessAsync().ConfigureAwait(false);
            var catalogDisplayWarnings = await new CatalogDisplayWarningRepository(_factory)
                .LoadAsync().ConfigureAwait(false);
            var catalogSaleSafety = await catalogState
                .EvaluateSaleSafetyForOfficialShopAsync()
                .ConfigureAwait(false);
            var sessionSettings = await settings.GetStringsAsync(new[]
            {
                LastSalesSyncSettingKey, LastSalesErrorSettingKey, SalesSyncInProgressSettingKey,
                RestoreNeedsReviewSettingKey, RestoreLastCompletedAtSettingKey,
                RestoreLastPreBackupPathSettingKey, PolicyContractVersionSettingKey,
                PolicyPaymentMethodsSettingKey, PolicyStaffOfflineMirrorSettingKey, PolicyTaxStatusSettingKey,
                PolicyWarningSettingKey
            }).ConfigureAwait(false);
            string Session(string key) => sessionSettings.TryGetValue(key, out var value) ? value : null;
            var lastSales = Session(LastSalesSyncSettingKey);
            var lastSalesError = Session(LastSalesErrorSettingKey);
            var salesSyncInProgress = SettingsRepository.ParseBool(Session(SalesSyncInProgressSettingKey)) == true;
            var restoreNeedsReview = SettingsRepository.ParseBool(Session(RestoreNeedsReviewSettingKey)) == true;
            var restoreCompletedAt = Session(RestoreLastCompletedAtSettingKey);
            var restorePreBackupPath = Session(RestoreLastPreBackupPathSettingKey);
            var policyContractVersion = Session(PolicyContractVersionSettingKey);
            var policyPaymentMethods = Session(PolicyPaymentMethodsSettingKey);
            var policyStaffOfflineMirror = Session(PolicyStaffOfflineMirrorSettingKey);
            var policyTaxStatus = Session(PolicyTaxStatusSettingKey);
            var policyWarning = Session(PolicyWarningSettingKey);
            var catalogRevisionMatchCode = RevisionMatchCode(
                catalogObservedRevision,
                catalogCommittedRevision);
            var requiresAttention =
                outbox.Blocked > 0 ||
                catalogOutbox.Blocked > 0 ||
                articleOutbox.FailedBlocked > 0 ||
                productImageDrain.Blocked > 0 ||
                restoreNeedsReview ||
                !string.IsNullOrWhiteSpace(policyWarning) ||
                !catalogSaleSafety.IsSaleSafe ||
                catalogExactness.Status != CatalogCompletenessStatus.Verified ||
                catalogExactness.RepairRequired ||
                string.Equals(catalogRevisionMatchCode, "mismatch", StringComparison.Ordinal) ||
                CatalogRequiresAttention(catalogBootstrapStatus, lastCatalogError, lastCatalogHasMore) ||
                !string.IsNullOrWhiteSpace(lastSalesError);
            var connectivityState = ConnectivityState(trustedSession);
            var baseSummary = SummaryText(
                connectivityState,
                outbox,
                catalogOutbox,
                lastCatalog,
                lastSales,
                restoreNeedsReview,
                salesSyncInProgress,
                catalogBootstrapStatus,
                lastCatalogError,
                lastCatalogHasMore,
                catalogSaleSafeAt,
                lastSalesError,
                catalogExactness,
                catalogSaleSafety,
                productImageDrain,
                emptyVerified);
            var articleUnresolved = articleOutbox.WaitingDependency +
                articleOutbox.Pending +
                articleOutbox.InProgress +
                articleOutbox.RetryWait +
                articleOutbox.FailedBlocked;
            var summaryText = articleUnresolved > 0
                ? baseSummary + " | " + T("sync.articleChanges") + ": " +
                    articleUnresolved.ToString(CultureInfo.InvariantCulture)
                : baseSummary;
            var productImageUnresolved = productImageDrain.Pending +
                productImageDrain.Retry +
                productImageDrain.Blocked +
                productImageDrain.InProgress;
            if (productImageUnresolved > 0)
            {
                summaryText += " | " + ProductImageStatusText(productImageDrain);
            }

            return new PosSyncStatusSnapshot
            {
                CatalogIsOnlyBlocker = emptyVerified && outbox.PendingOrRetry == 0 && outbox.InProgress == 0 && outbox.Blocked == 0 &&
                    catalogOutbox.PendingOrRetry == 0 && catalogOutbox.InProgress == 0 && catalogOutbox.Blocked == 0 &&
                    articleUnresolved == 0 && productImageUnresolved == 0 && !restoreNeedsReview &&
                    string.IsNullOrWhiteSpace(policyWarning) && string.IsNullOrWhiteSpace(lastSalesError),
                ArticleAffectedCount = articleOutbox.AffectedArticleCount,
                ArticleBlocked = articleOutbox.FailedBlocked,
                ArticleCompletedSinceLastView = articleCompletedSinceLastView,
                ArticleInProgress = articleOutbox.InProgress,
                ArticleLastTypedCode = SafeCode(articleOutbox.LastTypedCode),
                ArticleNextRetryText = FormatEpochMilliseconds(
                    articleDrain.NextRetryAt),
                ArticlePending = articleOutbox.Pending +
                    articleOutbox.WaitingDependency,
                ArticleRemainingDue = articleDrain.RemainingDue,
                ArticleRetry = articleOutbox.RetryWait,
                ArticleStatusText = ArticleStatusText(
                    articleOutbox,
                    articleCompletedSinceLastView),
                CatalogBootstrapText = emptyVerified ? emptyCatalogText : CatalogBootstrapText(
                    catalogBootstrapStatus,
                    lastCatalogHasMore,
                    lastCatalogError,
                    catalogSaleSafeAt,
                    catalogSaleSafety),
                CatalogCompletenessText = emptyVerified ? emptyCatalogText : CatalogCompletenessText(catalogExactness),
                CatalogCountsText = CatalogCountsText(catalogExactness),
                CatalogDisplayWarningCount = catalogDisplayWarnings.WarningCount,
                CatalogDisplayWarningText = CatalogDisplayWarningText(catalogDisplayWarnings),
                CatalogDisplayWarningRevision = catalogDisplayWarnings.Revision ?? string.Empty,
                CatalogCursorFingerprint = RedactedFingerprint(catalogCursor),
                CatalogDurationMilliseconds = ParseNonNegativeLong(catalogDuration),
                CatalogErrorCode = SafeCode(lastCatalogError),
                CatalogErrorAtText = FormatIso(lastCatalogErrorAt),
                CatalogErrorHttpStatus = SafeNumber(lastCatalogHttpStatus),
                CatalogErrorStage = SafeCode(lastCatalogErrorStage),
                CatalogErrorSupportId = SafeCode(lastCatalogIncidentId),
                CatalogErrorText = CatalogDiagnosticText(
                    lastCatalogError,
                    lastCatalogErrorStage,
                    lastCatalogHttpStatus,
                    lastCatalogIncidentId,
                    lastCatalogRetryable),
                CatalogHasError = !string.IsNullOrWhiteSpace(lastCatalogError),
                CatalogObservedRevisionFingerprint = RedactedFingerprint(catalogObservedRevision),
                CatalogCommittedRevisionFingerprint = RedactedFingerprint(catalogCommittedRevision),
                CatalogRevisionMatchCode = catalogRevisionMatchCode,
                CatalogFullRatioPercent = SafeNumber(catalogFullRatio),
                CatalogHasMore = lastCatalogHasMore,
                CatalogLastFullReasonCode = SafeCode(catalogLastFullReason),
                CatalogLastSuccessText = FormatIso(FirstNonEmpty(catalogLastSuccess, lastCatalog)),
                CatalogLastTriggerCode = SafeCode(catalogLastTrigger),
                CatalogPages = ParseNonNegativeLong(catalogPages),
                CatalogErrorPagesProcessed = ParseNonNegativeLong(lastCatalogPagesProcessed),
                CatalogErrorRowsApplied = ParseNonNegativeLong(lastCatalogRowsApplied),
                CatalogErrorRetryable = lastCatalogRetryable,
                CatalogRepairRequired = !emptyVerified && (catalogExactness.RepairRequired || catalogExactness.Status != CatalogCompletenessStatus.Verified),
                CatalogRepairText = emptyVerified ? T("history.catalogEmptyNextStep") : CatalogRepairText(catalogExactness, catalogSaleSafety),
                CatalogReadinessText = emptyVerified ? emptyCatalogText : CatalogReadinessText(
                    catalogSaleSafeAt,
                    catalogBootstrapStatus,
                    catalogSaleSafety),
                CatalogSaleSafe = catalogSaleSafety.IsSaleSafe,
                CatalogSaleSafetyCode = SafeCode(catalogSaleSafety.ReasonCode),
                CatalogSyncModeText = CatalogSyncModeText(
                    FirstNonEmpty(catalogDiagnosticMode, catalogSyncMode)),
                CatalogRows = ParseNonNegativeLong(catalogRows),
                CatalogVersionText = T("sync.catalog") + ": " + (string.IsNullOrWhiteSpace(lastCatalogVersion) ? T("sync.versionUnavailable") : lastCatalogVersion.Trim()),
                ConnectivityState = connectivityState,
                ConnectivityText = ConnectivityText(connectivityState),
                DeviceText = DeviceText(trustedSession),
                IsTrusted = trustedSession != null,
                IsSyncing = salesSyncInProgress || productImageDrain.InProgress > 0,
                ImportBlocked = catalogOutbox.Blocked,
                ImportInProgress = catalogOutbox.InProgress,
                ImportLastAckText = FormatEpochMilliseconds(catalogOutbox.LastAckedAt),
                ImportNextRetryText = FormatEpochMilliseconds(importDrain.NextRetryAt),
                ImportPending = catalogOutbox.Pending,
                ImportRemainingDue = importDrain.RemainingDue,
                ImportRetry = catalogOutbox.Retry,
                ProductImageBlocked = productImageDrain.Blocked,
                ProductImageInProgress = productImageDrain.InProgress,
                ProductImageNextRetryText = FormatEpochMilliseconds(
                    productImageDrain.NextRetryAt),
                ProductImageNextWakeText = FormatEpochMilliseconds(
                    productImageDrain.NextWakeAt),
                ProductImagePending = productImageDrain.Pending,
                ProductImageRemainingDue = productImageDrain.RemainingDue,
                ProductImageRetry = productImageDrain.Retry,
                ProductImageWaitingDependencies = productImageDrain.WaitingDependencies,
                LastCatalogSyncText = T("sync.lastCatalog") + ": " + FormatIso(lastCatalog),
                LastOnlineText = T("sync.sessionVerified") + ": " + FormatIso(trustedSession?.LastOkServerAt),
                LastSalesSyncText = T("sync.lastSaleSent") + ": " + FormatIso(lastSales),
                RequiresAttention = requiresAttention,
                PendingSalesText = DetailedPendingOutboxText(outbox, catalogOutbox),
                PolicyText = PolicyText(policyContractVersion, policyPaymentMethods, policyStaffOfflineMirror, policyTaxStatus, policyWarning),
                RestoreReviewText = RestoreReviewText(restoreNeedsReview, restoreCompletedAt, restorePreBackupPath),
                SalesAttentionText = SalesAttentionText(outbox, restoreNeedsReview),
                SalesBlocked = outbox.Blocked,
                SalesErrorText = T("sync.lastSalesError") + ": " + SafeCode(lastSalesError),
                SalesInProgress = outbox.InProgress,
                SalesLastAckText = FormatEpochMilliseconds(outbox.LastAckedAt),
                SalesNextRetryText = FormatEpochMilliseconds(salesDrain.NextRetryAt),
                SalesPending = outbox.Pending,
                SalesRemainingDue = salesDrain.RemainingDue,
                SalesRetry = outbox.Retry,
                StaffText = StaffText(trustedSession),
                SummaryText = summaryText
            };
        }

        private static string T(string key)
        {
            return PosLocalization.Current.Text(key);
        }

        private static string ArticleStatusText(
            ArticleMutationOutboxSummary summary,
            long completedSinceLastView)
        {
            return PosLocalization.F(
                "sync.articleStatus",
                summary.WaitingDependency + summary.Pending,
                summary.InProgress,
                summary.RetryWait,
                summary.FailedBlocked,
                completedSinceLastView,
                summary.AffectedArticleCount,
                SafeCode(summary.LastTypedCode));
        }

        private static string RevisionMatchCode(string observed, string committed)
        {
            var normalizedObserved = CatalogHeartbeatPolicy.NormalizeRevision(observed);
            var normalizedCommitted = CatalogHeartbeatPolicy.NormalizeRevision(committed);
            if (normalizedObserved.Length == 0 || normalizedCommitted.Length == 0)
            {
                return "unknown";
            }

            return string.Equals(normalizedObserved, normalizedCommitted, StringComparison.Ordinal)
                ? "match"
                : "mismatch";
        }

        private static string ConnectivityState(PosTrustedDeviceSession session)
        {
            if (session == null)
            {
                return "not_connected";
            }

            var authorization = PosOfflineAuthorizationLeasePolicy.Evaluate(
                session,
                DateTimeOffset.UtcNow);
            if (!authorization.Allowed)
            {
                return "reconnect";
            }

            if (TryParseIso(session.SessionExpiresAt, out var expiresAt) &&
                expiresAt <= DateTimeOffset.UtcNow)
            {
                return "reconnect";
            }

            if (!TryParseIso(session.LastOkServerAt, out var lastOk) ||
                lastOk < DateTimeOffset.UtcNow.AddMinutes(-10))
            {
                return "offline";
            }

            return "online";
        }

        private static string ConnectivityText(string state)
        {
            switch (state)
            {
                case "online":
                    return T("sync.online");
                case "offline":
                    return T("sync.offline");
                case "reconnect":
                    return T("sync.reconnectSession");
                default:
                    return T("sync.notConnected");
            }
        }

        private static string DeviceText(PosTrustedDeviceSession session)
        {
            if (session == null)
            {
                return T("sync.shop") + ": " + T("sync.notConnected") +
                    " | " + T("sync.device") + ": " + T("sync.notConnected");
            }

            return T("sync.shop") + ": " + SafeLabel(session.ShopCode) +
                " | " + T("sync.device") + ": " + ShortId(session.ShopDeviceId);
        }

        private static string StaffText(PosTrustedDeviceSession session)
        {
            if (session == null)
            {
                return T("sync.staffOnline") + ": " + T("sync.notConnected");
            }

            var staff = string.IsNullOrWhiteSpace(session.StaffDisplayName)
                ? session.StaffCode
                : session.StaffDisplayName;
            return T("sync.staffOnline") + ": " + SafeLabel(staff);
        }

        private static string SummaryText(
            string connectivityState,
            SalesSyncOutboxSummary outbox,
            CatalogImportOutboxSummary catalogOutbox,
            string lastCatalog,
            string lastSales,
            bool restoreNeedsReview,
            bool salesSyncInProgress,
            string catalogBootstrapStatus,
            string lastCatalogError,
            bool lastCatalogHasMore,
            string catalogSaleSafeAt,
            string lastSalesError,
            CatalogExactnessState catalogExactness,
            CatalogSaleSafetyEvaluation catalogSaleSafety,
            ProductImageOutboxDrainState productImageDrain,
            bool emptyVerified)
        {
            if (string.Equals((catalogBootstrapStatus ?? string.Empty).Trim(), "failed_auth_denied", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.reconnectSession") +
                    " | " + PendingOutboxText(outbox, catalogOutbox);
            }

            if (outbox.Blocked > 0 ||
                catalogOutbox.Blocked > 0 ||
                productImageDrain.Blocked > 0 ||
                restoreNeedsReview)
            {
                return T("sync.requiresAttention") +
                    " | " + ConnectivityText(connectivityState) +
                    " | " + PendingOutboxText(outbox, catalogOutbox) +
                    " | " + BlockedOutboxText(outbox, catalogOutbox);
            }

            if (!string.IsNullOrWhiteSpace(lastSalesError))
            {
                return T("sync.requiresAttention") +
                    " | " + ConnectivityText(connectivityState) +
                    " | " + T("sync.lastSalesError") + ": " + SafeCode(lastSalesError);
            }

            if (outbox.Retry > 0 ||
                catalogOutbox.Retry > 0 ||
                productImageDrain.Retry > 0)
            {
                return T("sync.retrySync") +
                    " | " + ConnectivityText(connectivityState) +
                    " | " + RetryOutboxText(outbox, catalogOutbox) +
                    " | " + PendingOutboxText(outbox, catalogOutbox);
            }

            if (outbox.PendingOrRetry > 0 ||
                catalogOutbox.PendingOrRetry > 0 ||
                productImageDrain.Pending > 0)
            {
                return T("sync.pendingSync") +
                    " | " + ConnectivityText(connectivityState) +
                    " | " + PendingOutboxText(outbox, catalogOutbox);
            }

            if (string.Equals((catalogBootstrapStatus ?? string.Empty).Trim(), "in_progress", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.catalogPreparing") +
                    " | " + ConnectivityText(connectivityState) +
                    " | " + PendingOutboxText(outbox, catalogOutbox);
            }

            if (string.Equals((catalogBootstrapStatus ?? string.Empty).Trim(), "updating", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.catalogUpdating") +
                    " | " + ConnectivityText(connectivityState) +
                    " | " + PendingOutboxText(outbox, catalogOutbox);
            }

            if (CatalogRequiresAttention(catalogBootstrapStatus, lastCatalogError, lastCatalogHasMore))
            {
                return CatalogAttentionText(catalogBootstrapStatus, lastCatalogHasMore) +
                    " | " + ConnectivityText(connectivityState) +
                    " | " + T("sync.lastCatalogError") + ": " + SafeCode(lastCatalogError);
            }

            if (emptyVerified)
            {
                return T("history.catalogEmptyVerified") + " | " + ConnectivityText(connectivityState);
            }

            if (catalogSaleSafety == null || !catalogSaleSafety.IsSaleSafe)
            {
                return T("sync.requiresAttention") +
                    " | " + CatalogSaleSafetyText(catalogSaleSafety) +
                    " | " + ConnectivityText(connectivityState);
            }

            if (catalogExactness == null || catalogExactness.Status != CatalogCompletenessStatus.Verified)
            {
                return T("sync.requiresAttention") +
                    " | " + CatalogCompletenessText(catalogExactness) +
                    " | " + ConnectivityText(connectivityState);
            }

            if (salesSyncInProgress || productImageDrain.InProgress > 0)
            {
                return T("sync.inProgress") +
                    " | " + ConnectivityText(connectivityState) +
                    " | " + PendingOutboxText(outbox, catalogOutbox) +
                    " | " + RetryOutboxText(outbox, catalogOutbox);
            }

            if (string.IsNullOrWhiteSpace(lastCatalog))
            {
                return T("sync.catalogNeverDownloaded") +
                    " | " + ConnectivityText(connectivityState) +
                    " | " + PendingOutboxText(outbox, catalogOutbox);
            }

            if (catalogSaleSafety.IsSaleSafe && !string.IsNullOrWhiteSpace(catalogSaleSafeAt))
            {
                return ConnectivityText(connectivityState) +
                    " | " + T("sync.catalogReady") +
                    " | " + T("sync.lastCatalog") + ": " + FormatIso(lastCatalog) +
                    " | " + PendingOutboxText(outbox, catalogOutbox);
            }

            return ConnectivityText(connectivityState) +
                " | " + T("sync.lastCatalog") + ": " + FormatIso(lastCatalog) +
                " | " + T("sync.lastSaleSent") + ": " + FormatIso(lastSales) +
                " | " + PendingOutboxText(outbox, catalogOutbox);
        }

        private static string ProductImageStatusText(ProductImageOutboxDrainState state)
        {
            return T("sync.productImageStatus") + ": " +
                PosLocalization.F(
                    "sync.center.queueCounts",
                    state.Pending,
                    state.Retry,
                    state.Blocked,
                    state.InProgress);
        }

        private static string PendingOutboxText(
            SalesSyncOutboxSummary salesOutbox,
            CatalogImportOutboxSummary catalogOutbox)
        {
            return T("sync.pendingSales") + ": " + salesOutbox.PendingOrRetry.ToString(CultureInfo.InvariantCulture) +
                " | " + T("sync.pendingCatalogImports") + ": " + catalogOutbox.PendingOrRetry.ToString(CultureInfo.InvariantCulture);
        }

        private static string DetailedPendingOutboxText(
            SalesSyncOutboxSummary salesOutbox,
            CatalogImportOutboxSummary catalogOutbox)
        {
            return T("sync.pendingSales") + ": " + salesOutbox.PendingOrRetry.ToString(CultureInfo.InvariantCulture) +
                " (" + T("sync.toRetry") + ": " + salesOutbox.Retry.ToString(CultureInfo.InvariantCulture) +
                ", " + T("sync.blockedAttention") + ": " + salesOutbox.Blocked.ToString(CultureInfo.InvariantCulture) + ")" +
                " | " + T("sync.pendingCatalogImports") + ": " + catalogOutbox.PendingOrRetry.ToString(CultureInfo.InvariantCulture) +
                " (" + T("sync.toRetry") + ": " + catalogOutbox.Retry.ToString(CultureInfo.InvariantCulture) +
                ", " + T("sync.blockedAttention") + ": " + catalogOutbox.Blocked.ToString(CultureInfo.InvariantCulture) + ")";
        }

        private static string BlockedOutboxText(
            SalesSyncOutboxSummary salesOutbox,
            CatalogImportOutboxSummary catalogOutbox)
        {
            return T("sync.blockedAttention") +
                " | " + T("sync.pendingSales") + ": " + salesOutbox.Blocked.ToString(CultureInfo.InvariantCulture) +
                " | " + T("sync.pendingCatalogImports") + ": " + catalogOutbox.Blocked.ToString(CultureInfo.InvariantCulture);
        }

        private static string RetryOutboxText(
            SalesSyncOutboxSummary salesOutbox,
            CatalogImportOutboxSummary catalogOutbox)
        {
            return T("sync.toRetry") +
                " | " + T("sync.pendingSales") + ": " + salesOutbox.Retry.ToString(CultureInfo.InvariantCulture) +
                " | " + T("sync.pendingCatalogImports") + ": " + catalogOutbox.Retry.ToString(CultureInfo.InvariantCulture);
        }

        private static bool CatalogRequiresAttention(
            string bootstrapStatus,
            string lastCatalogError,
            bool lastCatalogHasMore)
        {
            if (lastCatalogHasMore || !string.IsNullOrWhiteSpace(lastCatalogError))
            {
                return true;
            }

            var status = (bootstrapStatus ?? string.Empty).Trim();
            return string.Equals(status, "partial_has_more", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "failed_retryable", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "failed_auth_denied", StringComparison.OrdinalIgnoreCase);
        }

        private static string CatalogAttentionText(string bootstrapStatus, bool lastCatalogHasMore)
        {
            var status = (bootstrapStatus ?? string.Empty).Trim();
            if (string.Equals(status, "failed_auth_denied", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.reconnectSession");
            }

            if (lastCatalogHasMore ||
                string.Equals(status, "partial_has_more", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.catalogInterruptedResume");
            }

            if (string.Equals(status, "failed_retryable", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.catalogBootstrapFailed");
            }

            return T("sync.catalogPartial");
        }

        private static string CatalogBootstrapText(
            string bootstrapStatus,
            bool lastCatalogHasMore,
            string lastCatalogError,
            string catalogSaleSafeAt,
            CatalogSaleSafetyEvaluation catalogSaleSafety)
        {
            var status = SafeCode(bootstrapStatus);
            if (catalogSaleSafety != null &&
                catalogSaleSafety.IsSaleSafe &&
                !string.IsNullOrWhiteSpace(catalogSaleSafeAt) &&
                (string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(status, "completed_with_warnings", StringComparison.OrdinalIgnoreCase)))
            {
                return T("sync.catalogBootstrap") + ": " + T("sync.catalogSaleSafe") +
                    " | " + T("sync.lastCatalog") + ": " + FormatIso(catalogSaleSafeAt);
            }

            if (string.Equals(status, "in_progress", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.catalogBootstrap") + ": " + T("sync.catalogPreparing");
            }

            if (string.Equals(status, "updating", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.catalogBootstrap") + ": " + T("sync.catalogUpdating");
            }

            if (lastCatalogHasMore ||
                string.Equals(status, "partial_has_more", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.catalogBootstrap") + ": " + T("sync.catalogInterruptedResume") +
                    " | " + T("sync.lastCatalogError") + ": " + SafeCode(FirstNonEmpty(lastCatalogError, "has_more_not_drained"));
            }

            if (string.Equals(status, "failed_retryable", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "failed_auth_denied", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.catalogBootstrap") + ": " + T("sync.catalogBootstrapFailed") +
                    " | " + T("sync.lastCatalogError") + ": " + SafeCode(FirstNonEmpty(lastCatalogError, status));
            }

            return T("sync.catalogBootstrap") + ": " + status;
        }

        private static string CatalogDiagnosticText(
            string code,
            string stage,
            string httpStatus,
            string supportId,
            bool retryable)
        {
            var text = T("sync.lastCatalogError") + ": " + SafeCode(code);
            if (!string.IsNullOrWhiteSpace(stage))
            {
                text += " | stage=" + SafeCode(stage);
            }

            var status = SafeNumber(httpStatus);
            if (!string.Equals(status, "0", StringComparison.Ordinal))
            {
                text += " | HTTP=" + status;
            }

            if (!string.IsNullOrWhiteSpace(supportId))
            {
                text += " | supportId=" + SafeCode(supportId);
            }

            text += " | retry=" + (retryable ? "yes" : "no");
            return text;
        }

        private static string CatalogReadinessText(
            string catalogSaleSafeAt,
            string bootstrapStatus,
            CatalogSaleSafetyEvaluation catalogSaleSafety)
        {
            if (catalogSaleSafety != null &&
                catalogSaleSafety.IsSaleSafe &&
                !string.IsNullOrWhiteSpace(catalogSaleSafeAt))
            {
                return T("sync.catalogReady") + ": " + FormatIso(catalogSaleSafeAt);
            }

            if (string.Equals((bootstrapStatus ?? string.Empty).Trim(), "in_progress", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.catalogPreparing");
            }

            if (string.Equals((bootstrapStatus ?? string.Empty).Trim(), "updating", StringComparison.OrdinalIgnoreCase))
            {
                return T("sync.catalogUpdating");
            }

            return CatalogSaleSafetyText(catalogSaleSafety);
        }

        private static string CatalogCompletenessText(CatalogExactnessState exactness)
        {
            var status = exactness?.Status ?? CatalogCompletenessStatus.Unverified;
            string statusText;
            switch (status)
            {
                case CatalogCompletenessStatus.Verified:
                    statusText = T("sync.catalogCompletenessVerified");
                    break;
                case CatalogCompletenessStatus.Mismatch:
                    statusText = T("sync.catalogCompletenessMismatch");
                    break;
                default:
                    statusText = T("sync.catalogCompletenessUnverified");
                    break;
            }

            var text = T("sync.catalogCompleteness") + ": " + statusText;
            if (!string.IsNullOrWhiteSpace(exactness?.VerifiedAt) && status == CatalogCompletenessStatus.Verified)
            {
                text += " | " + T("sync.catalogVerifiedAt") + ": " + FormatIso(exactness.VerifiedAt);
            }

            if (!string.IsNullOrWhiteSpace(exactness?.Code) && status != CatalogCompletenessStatus.Verified)
            {
                text += " | " + T("sync.reason") + ": " + SafeCode(exactness.Code);
            }

            return text;
        }

        private static string CatalogCountsText(CatalogExactnessState exactness)
        {
            if (exactness == null || string.IsNullOrWhiteSpace(exactness.EvaluatedAt))
            {
                return T("sync.catalogLocalCounts") + ": " + T("sync.unavailable");
            }

            return T("sync.catalogLocalCounts") + ": " +
                T("sync.products") + " " + (exactness?.ActiveProducts ?? 0).ToString(CultureInfo.InvariantCulture) +
                " | " + T("sync.categories") + " " + (exactness?.ActiveCategories ?? 0).ToString(CultureInfo.InvariantCulture) +
                " | " + T("sync.suppliers") + " " + (exactness?.ActiveSuppliers ?? 0).ToString(CultureInfo.InvariantCulture);
        }

        private static string CatalogDisplayWarningText(CatalogDisplayWarningSnapshot warnings)
        {
            if (warnings == null || warnings.WarningCount <= 0)
            {
                return T("sync.catalogWarningsNone");
            }

            return PosLocalization.F(
                "sync.catalogWarnings",
                warnings.WarningCount,
                warnings.ProductsAffected,
                warnings.CategoriesAffected,
                warnings.SuppliersAffected,
                warnings.NormalizedCount,
                warnings.RemovedControlCount,
                warnings.ReplacementCharacterCount,
                warnings.FallbackCount);
        }

        private static string CatalogSyncModeText(string syncMode)
        {
            var normalized = (syncMode ?? string.Empty).Trim();
            string modeText;
            if (string.Equals(normalized, "full_refresh", StringComparison.OrdinalIgnoreCase))
            {
                modeText = T("sync.catalogModeFullRefresh");
            }
            else if (string.Equals(normalized, "delta", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "Incremental", StringComparison.OrdinalIgnoreCase))
            {
                modeText = T("sync.catalogModeDelta");
            }
            else if (string.Equals(normalized, "ResumeIncremental", StringComparison.OrdinalIgnoreCase))
            {
                modeText = T("sync.catalogInterruptedResume");
            }
            else if (string.Equals(normalized, "Full", StringComparison.OrdinalIgnoreCase))
            {
                modeText = T("sync.catalogModeFullRefresh");
            }
            else if (string.Equals(normalized, "Blocked", StringComparison.OrdinalIgnoreCase))
            {
                modeText = T("sync.blocked");
            }
            else
            {
                modeText = T("sync.unavailable");
            }

            return T("sync.catalogSyncMode") + ": " + modeText;
        }

        private static string CatalogRepairText(
            CatalogExactnessState exactness,
            CatalogSaleSafetyEvaluation catalogSaleSafety)
        {
            if (exactness != null &&
                (exactness.RepairRequired || exactness.Status != CatalogCompletenessStatus.Verified))
            {
                return T("sync.catalogRepairRequired") +
                    " | " + T("sync.reason") + ": " + SafeCode(exactness.Code);
            }

            if (catalogSaleSafety == null || !catalogSaleSafety.IsSaleSafe)
            {
                return CatalogSaleSafetyText(catalogSaleSafety);
            }

            if (exactness == null || exactness.Status == CatalogCompletenessStatus.Unverified)
            {
                return T("sync.catalogVerificationPending");
            }

            return T("sync.catalogRepairNotRequired");
        }

        private static string CatalogSaleSafetyText(CatalogSaleSafetyEvaluation evaluation)
        {
            return T("sync.catalogNotSaleSafe") +
                " | " + T("sync.reason") + ": " +
                SafeCode(evaluation?.ReasonCode);
        }

        private static string SalesAttentionText(SalesSyncOutboxSummary outbox, bool restoreNeedsReview)
        {
            if (outbox.Blocked <= 0 && !restoreNeedsReview)
            {
                return T("sync.noBlockedSales");
            }

            var text = T("sync.localSaleDoNotDelete");
            if (outbox.Blocked > 0)
            {
                text += " " + T("sync.blockedSales") + ": " + outbox.Blocked.ToString(CultureInfo.InvariantCulture) + ". " + T("sync.callSupport");
            }

            if (restoreNeedsReview)
            {
                text += " " + T("sync.restoreVerifyBeforeClose");
            }

            return text;
        }

        private static string RestoreReviewText(bool needsReview, string completedAt, string preBackupPath)
        {
            if (!needsReview)
            {
                return T("sync.restoreNoReview");
            }

            return T("sync.restoreNeedsReview") + " " + T("sync.lastRestore") + ": " +
                FormatIso(completedAt) +
                " | " + T("sync.preBackup") + ": " +
                SafePathLabel(preBackupPath);
        }

        private static string PolicyText(
            string contractVersion,
            string paymentMethods,
            string staffOfflineMirror,
            string taxStatus,
            string warning)
        {
            if (string.IsNullOrWhiteSpace(contractVersion))
            {
                return T("sync.policyUnavailable");
            }

            var text = T("sync.policyPos") + ": " + SafeCode(contractVersion) +
                " | " + T("sync.payments") + ": " + SafeCode(paymentMethods) +
                " | " + T("sync.offlineStaff") + ": " + SafeCode(staffOfflineMirror) +
                " | " + T("sync.tax") + ": " + SafeCode(taxStatus);

            if (!string.IsNullOrWhiteSpace(warning))
            {
                text += " | " + T("sync.attention") + ": " + SafeCode(warning);
            }

            return text;
        }

        private static string FormatIso(string value)
        {
            if (TryParseIso(value, out var parsed))
            {
                return parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            }

            return T("sync.never");
        }

        private static string FormatEpochMilliseconds(long? value)
        {
            if (!value.HasValue || value.Value <= 0)
            {
                return T("sync.never");
            }

            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(value.Value)
                    .ToLocalTime()
                    .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            }
            catch (ArgumentOutOfRangeException)
            {
                return T("sync.never");
            }
        }

        private static long ParseNonNegativeLong(string value)
        {
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? Math.Max(0L, parsed)
                : 0L;
        }

        private static string SafeNumber(string value)
        {
            return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                ? Math.Max(0m, parsed).ToString("0.###", CultureInfo.InvariantCulture)
                : "0";
        }

        private static string RedactedFingerprint(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return T("sync.none");
            }

            var fingerprint = CatalogShopStateRepository.FingerprintValue(value.Trim());
            return fingerprint.Length <= 12 ? fingerprint : fingerprint.Substring(0, 12);
        }

        private static bool TryParseIso(string value, out DateTimeOffset parsed)
        {
            return DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out parsed);
        }

        private static string SafeCode(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return T("sync.none");
            }

            var code = new string(value
                .Trim()
                .Where(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.')
                .Take(60)
                .ToArray());
            return code.Length == 0 ? T("sync.none") : code;
        }

        private static string FirstNonEmpty(string left, string right)
        {
            return string.IsNullOrWhiteSpace(left) ? right : left;
        }

        private static string SafeLabel(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return T("sync.unavailable");
            }

            var label = value.Trim();
            return label.Length > 40 ? label.Substring(0, 40) : label;
        }

        private static string SafePathLabel(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return T("sync.unavailable");
            }

            var fileName = System.IO.Path.GetFileName(value.Trim());
            return SafeLabel(fileName);
        }

        private static string ShortId(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return T("sync.unavailable");
            }

            var normalized = value.Trim();
            return normalized.Length <= 8 ? normalized : normalized.Substring(0, 8);
        }
    }

    public sealed class PosSyncStatusSnapshot
    {
        public bool CatalogIsOnlyBlocker { get; set; }
        public long ArticleAffectedCount { get; set; }
        public long ArticleBlocked { get; set; }
        public long ArticleCompletedSinceLastView { get; set; }
        public long ArticleInProgress { get; set; }
        public string ArticleLastTypedCode { get; set; } = string.Empty;
        public string ArticleNextRetryText { get; set; } = string.Empty;
        public long ArticlePending { get; set; }
        public long ArticleRemainingDue { get; set; }
        public long ArticleRetry { get; set; }
        public string ArticleStatusText { get; set; } = string.Empty;
        public string CatalogBootstrapText { get; set; } = string.Empty;
        public string CatalogCompletenessText { get; set; } = string.Empty;
        public string CatalogCountsText { get; set; } = string.Empty;
        public long CatalogDisplayWarningCount { get; set; }
        public string CatalogDisplayWarningRevision { get; set; } = string.Empty;
        public string CatalogDisplayWarningText { get; set; } = string.Empty;
        public string CatalogCursorFingerprint { get; set; } = string.Empty;
        public long CatalogDurationMilliseconds { get; set; }
        public string CatalogErrorAtText { get; set; } = string.Empty;
        public string CatalogErrorCode { get; set; } = string.Empty;
        public string CatalogErrorHttpStatus { get; set; } = string.Empty;
        public long CatalogErrorPagesProcessed { get; set; }
        public bool CatalogErrorRetryable { get; set; }
        public long CatalogErrorRowsApplied { get; set; }
        public string CatalogErrorStage { get; set; } = string.Empty;
        public string CatalogErrorSupportId { get; set; } = string.Empty;
        public string CatalogErrorText { get; set; } = string.Empty;
        public bool CatalogHasError { get; set; }
        public string CatalogObservedRevisionFingerprint { get; set; } = string.Empty;
        public string CatalogCommittedRevisionFingerprint { get; set; } = string.Empty;
        public string CatalogRevisionMatchCode { get; set; } = string.Empty;
        public string CatalogFullRatioPercent { get; set; } = string.Empty;
        public bool CatalogHasMore { get; set; }
        public string CatalogLastFullReasonCode { get; set; } = string.Empty;
        public string CatalogLastSuccessText { get; set; } = string.Empty;
        public string CatalogLastTriggerCode { get; set; } = string.Empty;
        public long CatalogPages { get; set; }
        public bool CatalogRepairRequired { get; set; }
        public string CatalogRepairText { get; set; } = string.Empty;
        public string CatalogReadinessText { get; set; } = string.Empty;
        public bool CatalogSaleSafe { get; set; }
        public string CatalogSaleSafetyCode { get; set; } = string.Empty;
        public string CatalogSyncModeText { get; set; } = string.Empty;
        public long CatalogRows { get; set; }
        public string CatalogVersionText { get; set; } = string.Empty;
        public string ConnectivityState { get; set; } = string.Empty;
        public string ConnectivityText { get; set; } = string.Empty;
        public string DeviceText { get; set; } = string.Empty;
        public bool IsTrusted { get; set; }
        public bool IsSyncing { get; set; }
        public long ImportBlocked { get; set; }
        public long ImportInProgress { get; set; }
        public string ImportLastAckText { get; set; } = string.Empty;
        public string ImportNextRetryText { get; set; } = string.Empty;
        public long ImportPending { get; set; }
        public long ImportRemainingDue { get; set; }
        public long ImportRetry { get; set; }
        public long ProductImageBlocked { get; set; }
        public long ProductImageInProgress { get; set; }
        public string ProductImageNextRetryText { get; set; } = string.Empty;
        public string ProductImageNextWakeText { get; set; } = string.Empty;
        public long ProductImagePending { get; set; }
        public long ProductImageRemainingDue { get; set; }
        public long ProductImageRetry { get; set; }
        public long ProductImageWaitingDependencies { get; set; }
        public string LastCatalogSyncText { get; set; } = string.Empty;
        public string LastOnlineText { get; set; } = string.Empty;
        public string LastSalesSyncText { get; set; } = string.Empty;
        public string PendingSalesText { get; set; } = string.Empty;
        public string PolicyText { get; set; } = string.Empty;
        public bool RequiresAttention { get; set; }
        public string RestoreReviewText { get; set; } = string.Empty;
        public string SalesAttentionText { get; set; } = string.Empty;
        public long SalesBlocked { get; set; }
        public string SalesErrorText { get; set; } = string.Empty;
        public long SalesInProgress { get; set; }
        public string SalesLastAckText { get; set; } = string.Empty;
        public string SalesNextRetryText { get; set; } = string.Empty;
        public long SalesPending { get; set; }
        public long SalesRemainingDue { get; set; }
        public long SalesRetry { get; set; }
        public string StaffText { get; set; } = string.Empty;
        public string SummaryText { get; set; } = string.Empty;
    }
}

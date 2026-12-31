using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Win7POS.Core;
using Win7POS.Core.Import;
using Win7POS.Core.ImportDb;
using Win7POS.Data.ImportDb;
using Win7POS.Core.Models;
using Win7POS.Core.Security;
using Win7POS.Wpf.Infrastructure.Security;
using Win7POS.Core.Online;
using Win7POS.Data;
using Win7POS.Data.Import;
using Win7POS.Data.Online;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Import;
using Win7POS.Wpf.Infrastructure;
using Win7POS.Wpf.Pos.Online;

namespace Win7POS.Wpf.UiSmokeHarness
{
    // Each run owns two new SQLite files and an in-memory HTTP peer. No socket is opened.
    internal sealed class OfflineRecoverySmoke
    {
        private readonly PosAdminWebOptions _options = new PosAdminWebOptions(new Uri("http://127.0.0.1:5101/"));
        private readonly PosTrustedDeviceStore _store = new PosTrustedDeviceStore("qa-offline-" + Guid.NewGuid().ToString("N"));
        private readonly FileLogger _log = new FileLogger("OfflineRecoverySmoke");
        private readonly PosFirstLoginResponse _identity = AuthorizationLeaseWpfSmoke.BuildResponse(true);
        private readonly PosDbOptions _a = NewDatabase();
        private readonly PosDbOptions _b = NewDatabase();
        private PosTrustedDeviceSession _session;
        private long _now = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds();
        private readonly HashSet<string> _accepted = new HashSet<string>();
        private readonly Dictionary<string, byte[]> _submitted = new Dictionary<string, byte[]>();
        private string _fault;
        private Func<Task<OutboxDrainResult>> _competingDrain;
        private bool _duplicateDispatch;
        private int _sends;
        private decimal _stock = 4.5m;

        private static PosDbOptions NewDatabase() => PosDbOptions.ForPath(Path.Combine(
            Path.GetDirectoryName(PosDbOptions.Default().DbPath), "replica-" + Guid.NewGuid().ToString("N") + ".db"));

        internal static Task RunAsync() => new OfflineRecoverySmoke().RunStationsAsync();
        private async Task RunStationsAsync()
        {
            using var first = PosDatabaseAuthorityLease.AcquireSyntheticNew(_a);
            using var second = PosDatabaseAuthorityLease.AcquireSyntheticNew(_b);
            try
            {
                _store.SaveFirstLogin(_identity);
                Require(_store.TryRead(out _session), "synthetic trust unavailable");
                foreach (var options in new[] { _a, _b })
                {
                    DbInitializer.EnsureCreated(options);
                    var factory = new SqliteConnectionFactory(options);
                    await new ShopOfficialSnapshotRepository(factory).SaveAsync(new OfficialShopSnapshot
                    {
                        ShopId = _session.ShopId, ShopCode = _session.ShopCode, ShopName = "Test",
                        ShopStatus = "active", Source = "qa_harness"
                    });
                    await new CatalogShopStateRepository(factory).EnsureAndLoadCursorAsync(_session.ShopId, _session.ShopCode);
                }
                var initial = await new PosCatalogPullService(new SqliteConnectionFactory(_a), _store, _log,
                    clientFactory: options => new PosAdminWebClient(options, new Transport(this, _ => Reply(Page(0)))))
                    .TryPullIncrementalCatalogAsync(_options, _session, CancellationToken.None);
                Require(initial.Completed && initial.CatalogSaleSafe, "station A initial " + initial.StatusCode);
                await CheckInactiveWorkbookAsync();
                var failures = new List<string>();
                foreach (var test in new Func<Task>[] { CheckSupplierAsync, CheckCatalogAsync, CheckSalesAsync })
                {
                    _fault = null;
                    _sends = 0;
                    _accepted.Clear();
                    _submitted.Clear();
                    try { await test(); }
                    catch (Exception ex) { failures.Add(test.Method.Name + " " + ex.Message); }
                }
                await CheckStatusAsync();
                Require(failures.Count == 0, string.Join(" | ", failures));
            }
            finally { _store.Clear(); }
        }

        private async Task CheckStatusAsync()
        {
            var factory = new SqliteConnectionFactory(_a);
            var view = new PosSyncStatusReader(factory, _store);
            var settings = new SettingsRepository(factory);
            const string more = "pos.catalog.last_has_more";
            const string viewed = "pos.article_mutation.completed_viewed";
            await settings.SetStringAsync(more, "YeS");
            await settings.SetStringAsync(viewed, "8");
            await settings.SetStringAsync("pos.restore.needs_sync_review", "TRUE");
            var snapshot = await view.ReadAsync(true);
            Require(snapshot.CatalogHasMore && await settings.GetStringAsync(viewed) == "0",
                "status read lost flag or intermediate write");
            await settings.SetStringAsync(more, "0");
            await settings.SetStringAsync("pos.restore.needs_sync_review", "no");
            using (var work = SqliteWorkMetrics.Begin())
            {
                var next = await view.ReadAsync();
                Require(!next.CatalogHasMore && next.RestoreReviewText != snapshot.RestoreReviewText &&
                    work.Connections <= 13, "stale status or excessive SQLite connections " + work.Connections);
            }
            Require(SettingsRepository.ParseBool(null) == null && SettingsRepository.ParseBool("unknown") == null &&
                SettingsRepository.ParseBool("1") == true && SettingsRepository.ParseBool("false") == false &&
                await new SettingsRepository(new SqliteConnectionFactory(_b)).GetStringAsync(viewed) == null,
                "boolean or station isolation regression");
        }

        private async Task CheckInactiveWorkbookAsync()
        {
            var path = Path.Combine(Path.GetDirectoryName(_a.DbPath), "dedicated-" + Guid.NewGuid().ToString("N") + ".xlsx");
            ProductDbExcelWriter.Write(path, new ProductDbWorkbook
            {
                Products = new[] { new ProductRow { Barcode = "00123", Name = "Tazza", RetailPrice = 2500,
                    SupplierId = 91, SupplierName = "F1", CategoryId = 92, CategoryName = "Casa" } },
                Suppliers = new[] { new SupplierRow { Id = 91, Name = "F1" } },
                Categories = new[] { new CategoryRow { Id = 92, Name = "Casa" } }
            });
            Execute("INSERT INTO suppliers(id,name) VALUES(91,'F1'); INSERT INTO categories(id,name) VALUES(92,'Casa')");
            var workflow = new ImportWorkflowService();
            var preview = await workflow.AnalyzeAsync(path, _a.DbPath);
            Require(preview.NewCount == 1, "dedicated workbook preview");
            await workflow.ApplyAsync(preview.RowsModel, preview.DiffModel, true, true, false, true, _a.DbPath);
            Execute("UPDATE suppliers SET is_active=0 WHERE id=91; UPDATE categories SET is_active=0 WHERE id=92");
            var prevented = false;
            try { await workflow.ApplyAsync(preview.RowsModel, preview.DiffModel, true, true, false, false, _a.DbPath); }
            catch (InvalidOperationException ex) { prevented = ex.Message.Contains("Inactive"); }
            Require(prevented && Value<int>(_a, @"SELECT (SELECT count(*) FROM products WHERE barcode='00123') +
                (SELECT is_active FROM suppliers WHERE id=91) + (SELECT is_active FROM categories WHERE id=92)") == 0,
                "deactivation between workbook preview and apply");
        }

        private static void Require(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException(detail);
        }

        private static T Value<T>(PosDbOptions options, string sql)
        {
            using var db = new SqliteConnectionFactory(options).Open();
            return db.QuerySingle<T>(sql);
        }

        private void Execute(string sql)
        {
            using var db = new SqliteConnectionFactory(_a).Open();
            db.Execute(sql);
        }

        private sealed class Transport : HttpMessageHandler
        {
            private readonly OfflineRecoverySmoke _owner;
            private readonly Func<byte[], HttpResponseMessage> _reply;
            internal Transport(OfflineRecoverySmoke owner, Func<byte[], HttpResponseMessage> reply)
            {
                _owner = owner;
                _reply = reply;
            }
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var compete = _owner._competingDrain;
                if (compete != null)
                {
                    _owner._competingDrain = null;
                    var count = _owner._sends;
                    await compete();
                    _owner._duplicateDispatch |= _owner._sends != count;
                }
                return _reply(await request.Content.ReadAsByteArrayAsync());
            }
        }

        private static T Read<T>(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);
        }

        private static HttpResponseMessage Reply<T>(T response)
        {
            using var stream = new MemoryStream();
            new DataContractJsonSerializer(typeof(T)).WriteObject(stream, response);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(stream.ToArray()) };
        }

        private HttpResponseMessage Outage(string key, byte[] operation)
        {
            if (_submitted.TryGetValue(key, out var saved))
                Require(operation.SequenceEqual(saved), "retry changed operation bytes");
            else
                _submitted.Add(key, operation);
            _sends++;
            if (_fault == "dns")
                throw new HttpRequestException("synthetic", new WebException("synthetic", WebExceptionStatus.NameResolutionFailure));
            if (_fault == "http_5xx")
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            return null;
        }

        private bool Accept(string key, Action apply = null)
        {
            if (_fault == "timeout") throw new TaskCanceledException();
            if (_fault == "network_error") throw new HttpRequestException();
            var first = _accepted.Add(key);
            if (first) apply?.Invoke();
            // Lost after remote commit. The next send must have the same key.
            if (_fault == "io_error") throw new IOException();
            return first;
        }

        private Task<OutboxDrainResult> SalesAsync()
        {
            var factory = new SqliteConnectionFactory(_a);
            return new PosSalesSyncService(factory, new SaleRepository(factory), _store, _log,
                options => new PosAdminWebClient(options, new Transport(this, SalesResponse)), () => _now)
                .TrySyncPendingAsync(_options, CancellationToken.None);
        }

        private HttpResponseMessage SalesResponse(byte[] body)
        {
            var request = Read<PosSalesSyncRequest>(body);
            var id = request.Sales.Single().ClientSaleId;
            if (_fault == "auth_denied" || _fault == "validation_failed")
            {
                _sends++;
                return Reply(new PosSalesSyncResponse { Ok = false, Code = _fault });
            }
            var outage = Outage(request.Batch.IdempotencyKey, body);
            if (outage != null) return outage;
            var accepted = Accept(request.Batch.IdempotencyKey);
            return Reply(new PosSalesSyncResponse
            {
                Ok = true, Code = "success", Shop = _identity.Shop,
                Batch = new PosSalesSyncBatchResponse { ClientBatchId = request.Batch.ClientBatchId,
                    PosSalesSyncBatchId = "batch-" + id, Status = "accepted" },
                Sales = new[] { new PosSalesSyncSaleAck { ClientSaleId = id, PosSaleId = "sale-" + id,
                    Status = accepted ? "accepted" : "duplicate" } }
            });
        }

        private async Task CheckSalesAsync()
        {
            var sales = new SaleRepository(new SqliteConnectionFactory(_a));
            var product = Value<long>(_a, "SELECT id FROM products WHERE barcode='GEN'");
            var factory = new SqliteConnectionFactory(_a);
            var users = new UserRepository(factory);
            var staff = _identity.Staff;
            await users.UpsertRemoteStaffMirrorAsync(new RemoteStaffMirrorInput
            {
                Credential = "2468", CredentialVersion = staff.CredentialVersion, DisplayName = staff.DisplayName,
                RemoteRoleKey = staff.RoleKey, RemoteShopId = _session.ShopId, RemoteStaffId = staff.StaffId,
                ShopCode = _session.ShopCode, StaffCode = staff.StaffCode
            });
            var username = await users.FindTrustedRemoteStaffUsernameAsync(_session.ShopId, _session.ShopCode,
                staff.StaffId, staff.StaffCode, staff.CredentialVersion);
            var cashier = new OperatorSession(users, new SecurityRepository(factory),
                new PosOfflineAuthorizationLeaseGuard(_store, () => DateTimeOffset.UtcNow));
            Require(await cashier.LoginAsync(username, "2468") == LoginResult.Success, "offline login");
            cashier.CurrentUser.PermissionCodes = new[] { PermissionCodes.PosPay, PermissionCodes.PosRefund };
            async Task<long> SaleAsync(string code)
            {
                using var lease = await cashier.BeginAuthorizationUseAsync(PermissionCodes.PosPay, "QA sale");
                return await sales.InsertAuthorizedSaleAsync(new Sale
                {
                    OperatorId = cashier.CurrentUser.Id, Code = code, CreatedAt = _now - 1000,
                    Kind = (int)SaleKind.Sale, Total = 2000, PaidCash = 2000
                }, new[] { new SaleLine { ProductId = product, Barcode = "GEN", Name = "Cup",
                    Quantity = 1, UnitPrice = 2000, LineTotal = 2000 } }, lease.CommitGuard);
            }
            var sale = await SaleAsync("ORDER-1");
            var line = (await sales.GetLinesBySaleIdAsync(sale)).Single();
            var grant = cashier.ApproveReversalAuthorization(cashier.CaptureReversalAuthorizationGrant(), PermissionCodes.PosRefund, false);
            long refund;
            using (var lease = await cashier.BeginReversalAuthorizationUseAsync(grant, false, "QA refund"))
                refund = await sales.InsertAuthorizedRefundOrVoidAsync(new Sale
                {
                    OperatorId = cashier.CurrentUser.Id, Code = "RETURN-1", CreatedAt = _now, Kind = (int)SaleKind.Refund, RelatedSaleId = sale,
                    Reason = "Return", Total = -2000, PaidCash = -2000
                }, new[] { new SaleLine { ProductId = product, Barcode = line.Barcode, Name = line.Name, Quantity = 1, UnitPrice = 2000,
                    LineTotal = -2000, RelatedOriginalLineId = line.Id } }, null, "refund", id => id.ToString(), lease.CommitGuard);
            Require(Value<int>(_a, "SELECT count(*) FROM sales_sync_outbox WHERE attempt_count=0") == 2 && _sends == 0,
                "offline registration attempted transport");
            Execute("UPDATE sales_sync_outbox SET attempt_count=10 WHERE sale_id=" + sale);
            await InterruptAsync("sales_sync_outbox", "sale_id=" + sale, SalesAsync, serviceUnavailableFirst: true);
            Require(_accepted.Count == 1, "refund sent before sale acknowledgement");
            Execute("UPDATE sales_sync_outbox SET attempt_count=10, next_retry_at=" + (_now + 901000) + " WHERE sale_id=" + refund);
            await ResumeAsync("sales_sync_outbox", "sale_id=" + sale, SalesAsync);
            await InterruptAsync("sales_sync_outbox", "sale_id=" + refund, SalesAsync);
            await ResumeAsync("sales_sync_outbox", "sale_id=" + refund, SalesAsync);
            Require(_accepted.Count == 2 && _submitted.Count == 2 && _sends == 12 &&
                Value<decimal>(_a, "SELECT stock_qty FROM product_meta WHERE barcode='GEN'") == 4.5m &&
                Value<int>(_a, "SELECT count(*) FROM sales WHERE sync_status='acked'") == 2,
                "sales ledger mismatch");

            Console.WriteLine("sale and refund acknowledged, 12 sends, 2 unique, stock 4.5");
            await SaleAsync("BLOCK");
            _fault = "validation_failed";
            Require((await SalesAsync()).Blocked == 1, "permanent error was retried");
            await SaleAsync("AUTH");
            _fault = "auth_denied";
            Require((await SalesAsync()).AuthenticationDenied, "denial did not stop sales");
            var count = _sends;
            _now += 3600000;
            Require((await SalesAsync()).Attempted == 0 && _sends == count &&
                Value<int>(_a, "SELECT count(*) FROM sales_sync_outbox WHERE status='failed_blocked'") == 1,
                "automatic restart after denied or permanent response");
            _fault = null;
        }

        private async Task InterruptAsync(string table, string filter, Func<Task<OutboxDrainResult>> send,
            bool serviceUnavailableFirst = false)
        {
            var where = " FROM " + table + " WHERE " + filter;
            var payload = Value<string>(_a, "SELECT idempotency_key || payload_hash || payload_json" + where);
            var attempt = 10;
            var faults = new[] { "timeout", serviceUnavailableFirst ? "http_5xx" : "dns",
                serviceUnavailableFirst ? "dns" : "http_5xx", "network_error", "io_error" };
            foreach (var fault in faults)
            {
                _fault = fault;
                if (fault == "network_error") _competingDrain = send;
                _now += 901000;
                var count = _sends;
                var result = await send();
                attempt++;
                var code = Value<string>(_a, "SELECT last_error_code" + where);
                Require(!_duplicateDispatch && _competingDrain == null && code == fault && result.Blocked == 0 && _sends == count + 1 &&
                    Value<int>(_a, "SELECT attempt_count" + where) == attempt &&
                    Value<string>(_a, "SELECT status" + where) == "retry",
                    table + " " + filter + " #" + attempt + " " + code + " " + result.DiagnosticCode + " blocked=" + result.Blocked);
                var due = Value<long>(_a, "SELECT next_retry_at" + where);
                var backoff = table == "sales_sync_outbox" ? Math.Min(attempt * 10000L, 300000L) : 900000L;
                Require(due == _now + backoff && (await send()).Attempted == 0 &&
                    Value<string>(_a, "SELECT idempotency_key || payload_hash || payload_json" + where) == payload,
                    "retry ignored schedule or changed operation");
            }
            _fault = null;
        }

        private async Task ResumeAsync(string table, string filter, Func<Task<OutboxDrainResult>> send)
        {
            var where = " FROM " + table + " WHERE " + filter;
            _now = Value<long>(_a, "SELECT next_retry_at" + where);
            var result = await send();
            Require(result.Acked == 1 && Value<string>(_a, "SELECT status" + where) == "acked",
                table + " restart " + result.DiagnosticCode);
        }

        private Task<OutboxDrainResult> SupplierAsync()
        {
            var outbox = new CatalogImportOutboxRepository(new SqliteConnectionFactory(_a));
            return new CatalogImportSyncService(outbox,
                options => new PosAdminWebClient(options, new Transport(this, SupplierResponse)), () => _now)
                .SyncPendingAsync(_options, _session, CancellationToken.None);
        }

        private HttpResponseMessage SupplierResponse(byte[] body)
        {
            var request = Read<PosCatalogImportRequest>(body);
            var row = request.Items.Single();
            // The import endpoint echoes a changing attempt counter. Compare the entire
            // operation apart from this required transport metadata, including payload hash.
            var attempt = request.Batch.AttemptCount;
            request.Batch.AttemptCount = 0;
            using var stream = new MemoryStream();
            new DataContractJsonSerializer(typeof(PosCatalogImportRequest)).WriteObject(stream, request);
            request.Batch.AttemptCount = attempt;
            var outage = Outage(request.Batch.IdempotencyKey, stream.ToArray());
            if (outage != null) return outage;
            var first = Accept(request.Batch.IdempotencyKey, () => _stock = decimal.Parse(row.Quantity, CultureInfo.InvariantCulture));
            return Reply(new PosCatalogImportResponse
            {
                Ok = true, Code = "accepted", ServerImportId = "import-1", Shop = _identity.Shop,
                Batch = new PosCatalogImportBatchResponse
                {
                    ClientImportId = request.Batch.ClientImportId, IdempotencyKey = request.Batch.IdempotencyKey,
                    PayloadHash = request.PayloadHash, AttemptCount = request.Batch.AttemptCount,
                    Status = first ? "accepted" : "duplicate"
                },
                RemoteProductIds = new[] { new PosCatalogImportRemoteProductIdAck
                    { Barcode = row.Barcode, ClientItemId = row.ClientItemId, RemoteProductId = "delivery" } },
                RemotePriceIds = new[] { "purchase", "retail" }.Select(type => new PosCatalogImportRemotePriceIdAck
                    { Barcode = row.Barcode, ClientItemId = row.ClientItemId, PriceType = type, RemotePriceId = "delivery-" + type }).ToArray()
            });
        }

        private async Task CheckSupplierAsync()
        {
            var applier = new SupplierExcelImportApplier(new SqliteConnectionFactory(_a));
            var table = SupplierImportAnalyzer.BuildRawTable("delivery", new IReadOnlyList<string>[]
            {
                new[] { "barcode", "productName", "Precio de compra", "Precio de venta", "Cantidad" },
                new[] { "LOAD", "Tazza", "1100", "2300", "2" }
            });
            var rows = SupplierImportAnalyzer.Analyze(table, Array.Empty<ProductDetailsRow>()).EditableRows.ToArray();
            var preview = await applier.BuildPreviewAsync(rows);
            var plan = CatalogImportOutboxPayloadBuilder.BuildSupplierExcelPlan(preview, "delivery.xlsx", "qa");
            await applier.ApplyAsync(preview, new SupplierExcelImportApplyOptions { CatalogImportOutboxPlan = plan });
            Require(plan.Entries.Count == 1 && preview.UpdatedProducts.Single().Updated.Quantity == "6.5" &&
                Value<decimal>(_a, "SELECT stock_qty FROM product_meta WHERE barcode='LOAD'") == 6.5m,
                "supplier did not add stock");
            var history = Value<int>(_a, "SELECT count(*) FROM product_price_history");
            Execute("UPDATE catalog_import_outbox SET attempt_count=10");
            await InterruptAsync("catalog_import_outbox", "1=1", SupplierAsync);
            await ResumeAsync("catalog_import_outbox", "1=1", SupplierAsync);
            Require((await SupplierAsync()).Attempted == 0 && _sends == 6 && _submitted.Count == 1 && _accepted.Count == 1 && _stock == 6.5m &&
                Value<decimal>(_a, "SELECT stock_qty FROM product_meta WHERE barcode='LOAD'") == _stock &&
                Value<int>(_a, "SELECT count(*) FROM catalog_import_outbox") == 1 &&
                Value<int>(_a, "SELECT count(*) FROM catalog_import_plan_part") == 1 &&
                Value<int>(_a, "SELECT count(*) FROM product_price_history") == history && history == 2, "delivery duplicated");
            Console.WriteLine("delivery acknowledged, 6 sends, 1 part, 2 history rows, stock 6.5");
            var next = CatalogImportOutboxPayloadBuilder.BuildSupplierExcelPlan(await applier.BuildPreviewAsync(rows), "delivery.xlsx", "qa");
            Require(next.Entries.Single().IdempotencyKey != plan.Entries.Single().IdempotencyKey,
                "a separate intentional delivery must have its own operation ID");
        }

        private async Task CheckCatalogAsync()
        {
            var b = new SqliteConnectionFactory(_b);
            var expected = 0;
            var bytes = 0L;
            var records = 0;
            var requests = 0;
            HttpResponseMessage Pull(byte[] body)
            {
                var request = Read<PosCatalogPullRequest>(body);
                Require(request.Limit == 1000 && (request.SyncCursor ?? "") == (expected == 0 ? "" : "cursor-" + expected),
                    "wrong cursor or page limit");
                var reply = Page(expected);
                if (expected < 10) expected++;
                records += reply.Catalog.Products.Length + reply.Catalog.Tombstones.Products.Length;
                requests++;
                var message = Reply(reply);
                bytes += message.Content.Headers.ContentLength.Value;
                return message;
            }
            Task<PosCatalogPullOutcome> RestartAsync() => new PosCatalogPullService(new SqliteConnectionFactory(_b),
                _store, _log, clientFactory: options => new PosAdminWebClient(options, new Transport(this, Pull)))
                .TryPullIncrementalCatalogAsync(_options, _session, CancellationToken.None);
            var initial = await RestartAsync();
            Require(initial.Completed && initial.CatalogSaleSafe, "bootstrap " + initial.StatusCode);
            var folder = Path.GetDirectoryName(_b.DbPath);
            var csv = Path.Combine(folder, "local-" + Guid.NewGuid().ToString("N") + ".csv");
            File.WriteAllText(csv, "Barcode;Name;Retail;Cost;Stock\r\nGEN;Cup;2500;1000;2");
            var importer = new ImportWorkflowService();
            var preview = await importer.AnalyzeAsync(csv, _b.DbPath, options: new ImportApplyOptions { UpdateStock = true });
            await importer.ApplyAsync(preview.RowsModel, preview.DiffModel, true, true, false, false, _b.DbPath, updateStock: true);
            var products = new ProductRepository(b);
            var local = await products.GetDetailsByBarcodeAsync("GEN");
            Require(local.UnitPrice == 2500 && local.StockQty == 2 &&
                Value<int>(_b, "SELECT (SELECT count(*) FROM article_mutation_outbox)+(SELECT count(*) FROM catalog_import_outbox)") == 0,
                "generic import was not local or did not replace quantity");
            var pending = await products.GetDetailsByBarcodeAsync("EDIT");
            await products.UpdateLocalArticleAsync(new LocalArticleUpdateRequest
            {
                ProductId = pending.Id, Barcode = pending.Barcode, PrimaryName = "Local draft",
                PurchasePrice = pending.PurchasePrice, RetailPrice = pending.UnitPrice, StockQuantity = pending.StockQty
            }, ProductWriteOrigin.LocalUserSave);

            records = 0;
            requests = 0;
            var interrupted = await RestartAsync();
            var binding = await new CatalogShopStateRepository(b).EnsureAndLoadCursorAsync(_session.ShopId, _session.ShopCode);
            Require(interrupted.HasMore && requests == 8 && records == 8000 && binding.Cursor == "cursor-9",
                "checkpoint " + interrupted.StatusCode + " pages=" + requests + " rows=" + records + " cursor=" + binding.Cursor);
            var resumed = await RestartAsync();
            Require(resumed.Completed && resumed.CatalogSaleSafe && requests == 9 && records == 8001,
                "resume " + resumed.StatusCode + " rows=" + records);
            var current = await products.GetDetailsByBarcodeAsync("GEN");
            Require(current.UnitPrice == 2300 && current.StockQty == 3.5m,
                "remote revision after local import " + current.UnitPrice + "/" + current.StockQty);
            Require((await products.GetDetailsByBarcodeAsync("LOAD")).StockQty == 6.5m &&
                (await products.GetDetailsByBarcodeAsync("EDIT")).Name == "Local draft" &&
                Value<int>(_b, "SELECT count(*) FROM article_mutation_outbox") == 1 &&
                await products.GetDetailsByBarcodeAsync("DROP") == null, "pending edit, deletion or stock lost");
            Require(Value<int>(_b, @"SELECT count(DISTINCT remote_product_id) FROM products WHERE is_active=1") == 8000 &&
                Value<int>(_b, "SELECT count(*) FROM products WHERE is_active=1") == 8000, "missing or duplicate product");
            var terminal = await new CatalogShopStateRepository(b).EnsureAndLoadCursorAsync(_session.ShopId, _session.ShopCode);
            Require(terminal.Cursor == "cursor-10", "terminal cursor");
            var size = bytes;
            var unchanged = await RestartAsync();
            Require(unchanged.Completed && requests == 10 && records == 8001 && bytes > size && bytes - size < 4096,
                "unchanged catalog transferred data " + unchanged.StatusCode + " bytes=" + (bytes - size));
            Console.WriteLine("catalog delta rows=" + records + " unchanged bytes=" + (bytes - size));
        }

        // Initial full snapshot, eight 1,000-change pages, one last change, then an empty delta.
        private PosCatalogPullResponse Page(int page)
        {
            var at = DateTime.UtcNow.AddMinutes(page).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
            PosCatalogProductResponse Product(string id, string barcode, int price = 2000, double stock = 4.5)
                => new PosCatalogProductResponse { ProductId = id, Barcode = barcode, ProductName = "Cup",
                    PurchasePrice = 1000, RetailPrice = price, StockQuantity = stock, UpdatedAt = at };
            var payload = new PosCatalogPayload
            {
                Categories = Array.Empty<PosCatalogCategoryResponse>(), Suppliers = Array.Empty<PosCatalogSupplierResponse>(),
                Prices = Array.Empty<PosCatalogPriceResponse>(), Products = Array.Empty<PosCatalogProductResponse>(),
                Tombstones = new PosCatalogTombstonesResponse { Products = Array.Empty<PosCatalogProductTombstoneResponse>(),
                    Categories = Array.Empty<PosCatalogCategoryTombstoneResponse>(), Suppliers = Array.Empty<PosCatalogSupplierTombstoneResponse>() }
            };
            if (page == 0)
                payload.Products = new[] { Product("local", "GEN"), Product("delivery", "LOAD"),
                    Product("df18cd06-1001-4444-8901-880012345678", "EDIT"), Product("deleted", "DROP") };
            else if (page <= 8)
            {
                var list = new List<PosCatalogProductResponse>();
                if (page == 1)
                {
                    list.Add(Product("local", "GEN", 2300, 3.5));
                    list.Add(Product("df18cd06-1001-4444-8901-880012345678", "EDIT", 2200));
                    payload.Tombstones.Products = new[] { new PosCatalogProductTombstoneResponse
                        { ProductId = "deleted", DeletedAt = at, UpdatedAt = at } };
                }
                for (var n = list.Count + payload.Tombstones.Products.Length; n < 1000; n++)
                {
                    var key = "ITEM" + (page * 1000 + n).ToString(CultureInfo.InvariantCulture);
                    list.Add(Product(key, key));
                }
                payload.Products = list.ToArray();
            }
            else if (page == 9) payload.Products = new[] { Product("delivery", "LOAD", 2300, (double)_stock) };
            var total = page == 0 ? 4 : 8000;
            return new PosCatalogPullResponse
            {
                Catalog = payload, HasMore = page >= 1 && page <= 8, Ok = true, Code = "success",
                CatalogSummary = new PosCatalogSummaryResponse { Products = total, ActiveProducts = total, Prices = 0, Categories = 0, Suppliers = 0 },
                CatalogVersion = page == 0 ? "v1" : "v2", SchemaVersion = PosOnlineContract.CatalogPullSchemaVersion,
                Policy = AuthoritativeCatalogDrainLoopbackHarness.ValidPolicy(), GeneratedAt = at, ServerTime = at,
                Shop = _identity.Shop, SyncCursor = "cursor-" + Math.Min(page + 1, 10), SyncMode = page == 0 ? "full_refresh" : "delta"
            };
        }
    }
}

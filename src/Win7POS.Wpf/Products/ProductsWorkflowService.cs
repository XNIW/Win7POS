using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Win7POS.Core;
using Win7POS.Core.Audit;
using Win7POS.Core.ImportDb;
using Win7POS.Core.Models;
using Win7POS.Core.Online;
using Win7POS.Core.Products;
using Win7POS.Core.Receipt;
using Win7POS.Data;
using Win7POS.Data.ImportDb;
using Win7POS.Data.Images;
using Win7POS.Data.Online;
using Win7POS.Data.Repositories;
using System.Linq;
using Win7POS.Wpf.Infrastructure;
using Win7POS.Wpf.Localization;
using Win7POS.Wpf.Pos.Online;

namespace Win7POS.Wpf.Products
{
    public sealed class ProductsWorkflowService
    {
        private readonly FileLogger _logger = new FileLogger("ProductsWorkflowService");
        private readonly ProductRepository _products;
        private readonly CategoryRepository _categories;
        private readonly SupplierRepository _suppliers;
        private readonly AuditLogRepository _audit = new AuditLogRepository();
        private readonly PosDbOptions _options;
        private readonly ProductPagingCoordinator _paging = new ProductPagingCoordinator(maximumAnchors: 32);
        private readonly SemaphoreSlim _pagingGate;
        private readonly Func<CancellationToken, Task<ProductCatalogStats>> _readStats;

        public static ProductsWorkflowService CreateDefault()
        {
            return new ProductsWorkflowService();
        }

        public ProductsWorkflowService() : this(new SemaphoreSlim(1, 1), null) { }

        internal ProductsWorkflowService(SemaphoreSlim pagingGate, Func<CancellationToken, Task<ProductCatalogStats>> readStats)
        {
            _pagingGate = pagingGate ?? throw new ArgumentNullException(nameof(pagingGate));
            _options = PosDbOptions.Default();
            var factory = new SqliteConnectionFactory(_options);
            _products = new ProductRepository(factory);
            _readStats = readStats ?? _products.GetCatalogStatsAsync;
            _categories = new CategoryRepository(factory);
            _suppliers = new SupplierRepository(factory);
        }

        public Task<IReadOnlyList<Product>> SearchAsync(string query, int limit = 200)
        {
            return _products.SearchAsync(query, limit);
        }

        public Task<IReadOnlyList<ProductDetailsRow>> SearchDetailsAsync(string query, int limit = 200, int? categoryId = null)
        {
            return _products.SearchDetailsAsync(query, limit, categoryId);
        }

        public Task<int> CountDetailsAsync(string query, int? categoryId = null, int? supplierId = null)
        {
            return _products.CountDetailsAsync(query, categoryId, supplierId);
        }

        public Task<ProductCatalogStats> GetCatalogStatsAsync() => GetCatalogStatsAsync(CancellationToken.None);

        internal Task<ProductCatalogStats> GetCatalogStatsAsync(CancellationToken cancellationToken) =>
            Task.Run(() => _readStats(cancellationToken), cancellationToken);

        public async Task<ProductPageResult> LoadDetailsPageAsync(
            string query,
            int targetPage,
            int pageSize,
            int? categoryId = null,
            int? supplierId = null)
        {
            if (targetPage <= 0) throw new ArgumentOutOfRangeException(nameof(targetPage));
            if (pageSize <= 0) throw new ArgumentOutOfRangeException(nameof(pageSize));

            await _pagingGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var requestedPage = targetPage;
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    var revision = CatalogEvents.Revision;
                    var filter = new ProductPageFilter(query, categoryId, supplierId, pageSize, revision);
                    var plan = _paging.Plan(filter, requestedPage);
                    // The provider's async surface can complete database work synchronously.
                    // Force COUNT/query/materialization off the WPF dispatcher.
                    var snapshot = await Task.Run(
                        () => _products.SearchDetailsPageAsync(filter, plan)).ConfigureAwait(false);

                    if (CatalogEvents.Revision != revision || _paging.StateVersion != plan.StateVersion)
                    {
                        _paging.Reset();
                        requestedPage = 1;
                        continue;
                    }

                    var totalPages = Math.Max(
                        1,
                        (int)(((long)snapshot.TotalCount + pageSize - 1L) / pageSize));
                    if (plan.TargetPage > totalPages)
                    {
                        _paging.Reset();
                        requestedPage = totalPages;
                        continue;
                    }

                    var first = snapshot.Items.Count == 0
                        ? null
                        : filter.CreateCursor(snapshot.Items[0].Barcode, snapshot.Items[0].Id);
                    var last = snapshot.Items.Count == 0
                        ? null
                        : filter.CreateCursor(
                            snapshot.Items[snapshot.Items.Count - 1].Barcode,
                            snapshot.Items[snapshot.Items.Count - 1].Id);

                    try
                    {
                        _paging.Accept(
                            filter,
                            plan,
                            first,
                            last,
                            snapshot.Items.Count,
                            snapshot.TotalCount);
                    }
                    catch (InvalidOperationException) when (_paging.StateVersion != plan.StateVersion)
                    {
                        requestedPage = 1;
                        continue;
                    }

                    if (CatalogEvents.Revision != revision)
                    {
                        _paging.Reset();
                        requestedPage = 1;
                        continue;
                    }

                    return new ProductPageResult(
                        snapshot.Items,
                        plan.TargetPage,
                        snapshot.TotalCount,
                        plan.UsedOffsetFallback,
                        filter.Fingerprint,
                        revision);
                }

                throw new InvalidOperationException("Catalog changed repeatedly while loading the product page.");
            }
            finally
            {
                _pagingGate.Release();
            }
        }

        public void ResetProductPaging() => _paging.Reset();

        public Task<ProductDetailsRow> GetDetailsByIdAsync(long productId)
        {
            return _products.GetDetailsByIdAsync(productId);
        }

        public Task<ProductDetailsRow> GetByBarcodeDetailsAsync(string barcode)
        {
            return _products.GetDetailsByBarcodeAsync(barcode ?? string.Empty);
        }

        public Task<IReadOnlyList<CategoryListItem>> GetCategoriesAsync() => Task.Run(() => _categories.ListAllAsync());
        public Task<IReadOnlyList<SupplierListItem>> GetSuppliersAsync() => Task.Run(() => _suppliers.ListAllAsync());

        public async Task UpdateAsync(long productId, string name, long priceMinor)
        {
            if (productId <= 0) throw new ArgumentException(PosLocalization.T("products.invalidProductId"));
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException(PosLocalization.T("products.nameRequired"));
            if (priceMinor < 0) throw new ArgumentException(PosLocalization.T("products.priceInvalid"));
            SalesReceiptContentPolicy.EnsureValidProductIdentity(null, name);

            var before = await _products.GetDetailsByIdAsync(productId)
                .ConfigureAwait(false);
            if (before == null)
                throw new InvalidOperationException(PosLocalization.T("products.notFound"));
            await _products.UpdateLocalArticleAsync(
                BuildLocalUpdateRequest(
                    before,
                    before.Barcode,
                    name,
                    priceMinor,
                    before.PurchasePrice,
                    before.SupplierId,
                    before.SupplierName,
                    before.CategoryId,
                    before.CategoryName,
                    before.StockQty,
                    before.ArticleCode,
                    before.Name2,
                    "count_correction"),
                ProductWriteOrigin.LocalUserSave).ConfigureAwait(false);
            CatalogEvents.RaiseCatalogChanged(before?.Barcode);
            SignalArticleMutationSync();

            var details = AuditDetails.Kv(
                ("productId", productId.ToString()),
                ("barcode", before == null ? string.Empty : before.Barcode),
                ("oldName", before == null ? string.Empty : before.Name),
                ("newName", name.Trim()),
                ("oldPrice", before == null ? string.Empty : before.UnitPrice.ToString()),
                ("newPrice", priceMinor.ToString()));
            await _audit.AppendAsync(_options, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), AuditActions.ProductUpdate, details).ConfigureAwait(false);
        }

        public async Task<string> ExportCsvAsync()
        {
            AppPaths.EnsureCreated();
            var outPath = Path.Combine(AppPaths.ExportsDirectory, "products_" + DateTime.Now.ToString("yyyyMMdd") + ".csv");
            var rows = await _products.ListAllAsync().ConfigureAwait(false);

            using (var sw = new StreamWriter(outPath, false, Encoding.UTF8))
            {
                await sw.WriteLineAsync("id;barcode;name;unitPriceMinor").ConfigureAwait(false);
                foreach (var p in rows)
                {
                    await sw.WriteLineAsync(
                        p.Id + ";" +
                        Escape(p.Barcode) + ";" +
                        Escape(p.Name) + ";" +
                        p.UnitPrice).ConfigureAwait(false);
                }
            }

            _logger.LogInfo("Products CSV exported: " + outPath);
            return outPath;
        }

        /// <summary>Export prodotti in un singolo file CSV: Barcode, Nome, Cod. articolo, Secondo nome, Vendita, Acquisto, Stock, Fornitore, Categoria.</summary>
        public async Task ExportSingleCsvAsync(string csvFilePath)
        {
            if (string.IsNullOrWhiteSpace(csvFilePath)) throw new ArgumentException("Path is empty.");
            var details = await _products.ListAllDetailsAsync().ConfigureAwait(false);
            var dir = Path.GetDirectoryName(csvFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using (var sw = new StreamWriter(csvFilePath, false, Encoding.UTF8))
            {
                await sw.WriteLineAsync("Barcode;Nome;Cod. articolo;Secondo nome;Vendita;Acquisto;Stock;Fornitore;Categoria").ConfigureAwait(false);
                foreach (var d in details)
                {
                    await sw.WriteLineAsync(
                        Escape(d.Barcode) + ";" + Escape(d.Name) + ";" + Escape(d.ArticleCode) + ";" + Escape(d.Name2) + ";" +
                        d.UnitPrice + ";" + d.PurchasePrice + ";" + d.StockQty.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";" + Escape(d.SupplierName) + ";" + Escape(d.CategoryName)).ConfigureAwait(false);
                }
            }
            _logger.LogInfo("Export CSV single file completed: " + csvFilePath);
        }

        /// <summary>Export completo in un file XLSX (Products, Suppliers, Categories, PriceHistory).</summary>
        public async Task ExportWorkbookAsync(string xlsxPath)
        {
            if (string.IsNullOrWhiteSpace(xlsxPath)) throw new ArgumentException("Path is empty.");
            var details = await _products.ListAllDetailsAsync().ConfigureAwait(false);
            var categories = await _categories.ListAllAsync().ConfigureAwait(false);
            var suppliers = await _suppliers.ListAllAsync().ConfigureAwait(false);
            var history = await _products.ListAllPriceHistoryAsync().ConfigureAwait(false);

            var products = details.Select(d => new ProductRow
            {
                Barcode = d.Barcode ?? "",
                ArticleCode = d.ArticleCode ?? "",
                Name = d.Name ?? "",
                Name2 = d.Name2 ?? "",
                PurchasePrice = d.PurchasePrice,
                PurchaseOld = d.PurchaseOld,
                RetailOld = d.RetailOld,
                RetailPrice = d.UnitPrice,
                SupplierId = d.SupplierId,
                SupplierName = d.SupplierName ?? "",
                CategoryId = d.CategoryId,
                CategoryName = d.CategoryName ?? "",
                StockQty = d.StockQty
            }).ToList();

            var supplierRows = suppliers.Select(s => new SupplierRow { Id = s.Id, Name = s.Name ?? "" }).ToList();
            var categoryRows = categories.Select(c => new CategoryRow { Id = c.Id, Name = c.Name ?? "" }).ToList();
            var historyRows = history.Select(h => new PriceHistoryRow
            {
                ProductBarcode = h.ProductBarcode ?? "",
                Timestamp = h.ChangedAt ?? "",
                Type = h.PriceType ?? "retail",
                OldPrice = h.OldPrice,
                NewPrice = h.NewPrice,
                Source = h.Source ?? ""
            }).ToList();

            var workbook = new ProductDbWorkbook
            {
                Products = products,
                Suppliers = supplierRows,
                Categories = categoryRows,
                PriceHistory = historyRows
            };
            ProductDbExcelWriter.Write(xlsxPath, workbook);
            _logger.LogInfo("Export XLSX completed: " + xlsxPath);
        }

        /// <summary>Export bundle CSV in una cartella: Products.csv, Suppliers.csv, Categories.csv, PriceHistory.csv.</summary>
        public async Task ExportCsvBundleAsync(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                throw new ArgumentException("Cartella non valida.");
            var details = await _products.ListAllDetailsAsync().ConfigureAwait(false);
            var categories = await _categories.ListAllAsync().ConfigureAwait(false);
            var suppliers = await _suppliers.ListAllAsync().ConfigureAwait(false);
            var history = await _products.ListAllPriceHistoryAsync().ConfigureAwait(false);

            var productsPath = Path.Combine(folderPath, "Products.csv");
            using (var sw = new StreamWriter(productsPath, false, Encoding.UTF8))
            {
                await sw.WriteLineAsync("Barcode;ArticleCode;Name;Name2;PurchasePrice;RetailPrice;SupplierName;CategoryName;StockQty").ConfigureAwait(false);
                foreach (var d in details)
                {
                    await sw.WriteLineAsync(
                        Escape(d.Barcode) + ";" + Escape(d.ArticleCode) + ";" + Escape(d.Name) + ";" + Escape(d.Name2) + ";" +
                        d.PurchasePrice + ";" + d.UnitPrice + ";" + Escape(d.SupplierName) + ";" + Escape(d.CategoryName) + ";" + d.StockQty).ConfigureAwait(false);
                }
            }
            var suppliersPath = Path.Combine(folderPath, "Suppliers.csv");
            using (var sw = new StreamWriter(suppliersPath, false, Encoding.UTF8))
            {
                await sw.WriteLineAsync("Id;Name").ConfigureAwait(false);
                foreach (var s in suppliers)
                    await sw.WriteLineAsync(s.Id + ";" + Escape(s.Name)).ConfigureAwait(false);
            }
            var categoriesPath = Path.Combine(folderPath, "Categories.csv");
            using (var sw = new StreamWriter(categoriesPath, false, Encoding.UTF8))
            {
                await sw.WriteLineAsync("Id;Name").ConfigureAwait(false);
                foreach (var c in categories)
                    await sw.WriteLineAsync(c.Id + ";" + Escape(c.Name)).ConfigureAwait(false);
            }
            var historyPath = Path.Combine(folderPath, "PriceHistory.csv");
            using (var sw = new StreamWriter(historyPath, false, Encoding.UTF8))
            {
                await sw.WriteLineAsync("ProductBarcode;Timestamp;Type;OldPrice;NewPrice;Source").ConfigureAwait(false);
                foreach (var h in history)
                    await sw.WriteLineAsync(Escape(h.ProductBarcode) + ";" + Escape(h.ChangedAt) + ";" + Escape(h.PriceType) + ";" + (h.OldPrice?.ToString() ?? "") + ";" + h.NewPrice + ";" + Escape(h.Source)).ConfigureAwait(false);
            }
            _logger.LogInfo("Export CSV bundle completed: " + folderPath);
        }

        /// <summary>Storico prezzi per prodotto (risolto da productId a barcode).</summary>
        public async Task<IReadOnlyList<ProductPriceHistoryRow>> GetPriceHistoryAsync(long productId)
        {
            if (productId <= 0) return Array.Empty<ProductPriceHistoryRow>();
            var product = await _products.GetByIdAsync(productId).ConfigureAwait(false);
            if (product == null || string.IsNullOrEmpty(product.Barcode)) return Array.Empty<ProductPriceHistoryRow>();
            return await _products.GetPriceHistoryByBarcodeAsync(product.Barcode).ConfigureAwait(false);
        }

        /// <summary>Aggiorna prezzi e scrive storico (stessa transazione). source es. MANUAL_EDIT, IMPORT.</summary>
        public async Task UpdateProductPricesAsync(long productId, int newPurchasePrice, long newRetailPrice, string source,
            ProductDetailsRow opened = null)
        {
            if (opened != null && opened.Id != productId) throw new ArgumentException(nameof(opened));
            var current = opened ?? await _products.GetDetailsByIdAsync(productId)
                .ConfigureAwait(false);
            if (current == null)
                throw new InvalidOperationException(PosLocalization.T("products.notFound"));
            await _products.UpdateLocalArticleAsync(
                BuildLocalUpdateRequest(
                    current,
                    current.Barcode,
                    current.Name,
                    newRetailPrice,
                    newPurchasePrice,
                    current.SupplierId,
                    current.SupplierName,
                    current.CategoryId,
                    current.CategoryName,
                    current.StockQty,
                    current.ArticleCode,
                    current.Name2,
                    "count_correction"),
                ProductWriteOrigin.LocalUserSave).ConfigureAwait(false);
            // Invalidate product-page cursors without refreshing live cart prices;
            // sale-line price ownership remains immutable once added to the cart.
            CatalogEvents.AdvanceRevision();
            SignalArticleMutationSync();
        }

        private static string Escape(string s)
        {
            var value = SanitizeCsvFormula(s ?? string.Empty);
            return value.IndexOfAny(new[] { ';', ',', '"' }) >= 0
                ? "\"" + value.Replace("\"", "\"\"") + "\""
                : value;
        }

        private static string SanitizeCsvFormula(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            var normalized = value.Replace("\r", "").Replace("\n", " ");
            var index = 0;
            while (index < normalized.Length && IsCsvLeadingPadding(normalized[index]))
                index++;

            if (index < normalized.Length && IsCsvFormulaPrefix(normalized[index]))
                return "'" + normalized;

            return normalized;
        }

        private static bool IsCsvLeadingPadding(char value)
        {
            return value == ' ' || value == '\u00A0';
        }

        private static bool IsCsvFormulaPrefix(char value)
        {
            return value == '=' || value == '+' || value == '-' || value == '@' || value == '\t';
        }

        public async Task CreateProductAsync(string barcode, string name, long unitPriceMinor, int purchasePriceMinor, int? supplierId, string supplierName, int? categoryId, string categoryName, decimal stockQty, string articleCode = null, string name2 = null)
        {
            if (string.IsNullOrWhiteSpace(barcode)) throw new ArgumentException(PosLocalization.T("products.barcodeRequired"));
            SalesReceiptContentPolicy.EnsureValidProductIdentity(barcode, name);
            var normalizedBarcode = barcode.Trim();
            await _products.CreateLocalArticleAsync(
                new LocalArticleCreateRequest
                {
                    Barcode = normalizedBarcode,
                    PrimaryName = name?.Trim() ?? string.Empty,
                    RetailPrice = unitPriceMinor,
                    PurchasePrice = purchasePriceMinor,
                    SupplierId = supplierId,
                    SupplierName = supplierName ?? string.Empty,
                    CategoryId = categoryId,
                    CategoryName = categoryName ?? string.Empty,
                    InitialStock = stockQty,
                    ItemNumber = articleCode,
                    SecondaryName = name2,
                    OccurredAt = DateTimeOffset.UtcNow
                },
                ProductWriteOrigin.LocalUserSave).ConfigureAwait(false);
            CatalogEvents.RaiseCatalogChanged(normalizedBarcode);
            SignalArticleMutationSync();
            await _audit.AppendAsync(_options, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), AuditActions.ProductCreate, AuditDetails.Kv(("barcode", normalizedBarcode), ("name", name?.Trim() ?? string.Empty))).ConfigureAwait(false);
        }

        public async Task DuplicateProductAsync(long sourceProductId, string barcode, string name, long unitPriceMinor, int purchasePriceMinor, int? supplierId, string supplierName, int? categoryId, string categoryName, decimal stockQty, string articleCode = null, string name2 = null)
        {
            if (sourceProductId <= 0)
                throw new ArgumentException(PosLocalization.T("products.invalidProductId"));
            if (string.IsNullOrWhiteSpace(barcode))
                throw new ArgumentException(PosLocalization.T("products.barcodeRequired"));
            SalesReceiptContentPolicy.EnsureValidProductIdentity(barcode, name);
            var normalizedBarcode = barcode.Trim();
            await _products.CreateLocalArticleAsync(
                new LocalArticleCreateRequest
                {
                    Barcode = normalizedBarcode,
                    PrimaryName = name?.Trim() ?? string.Empty,
                    RetailPrice = unitPriceMinor,
                    PurchasePrice = purchasePriceMinor,
                    SupplierId = supplierId,
                    SupplierName = supplierName ?? string.Empty,
                    CategoryId = categoryId,
                    CategoryName = categoryName ?? string.Empty,
                    InitialStock = stockQty,
                    ItemNumber = articleCode,
                    SecondaryName = name2,
                    DuplicateSourceProductId = sourceProductId,
                    OccurredAt = DateTimeOffset.UtcNow
                },
                ProductWriteOrigin.LocalUserSave).ConfigureAwait(false);
            CatalogEvents.RaiseCatalogChanged(normalizedBarcode);
            SignalArticleMutationSync();
            await _audit.AppendAsync(_options, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), AuditActions.ProductCreate, AuditDetails.Kv(("barcode", normalizedBarcode), ("name", name?.Trim() ?? string.Empty), ("duplicateSourceProductId", sourceProductId.ToString()))).ConfigureAwait(false);
        }

        /// <summary>Alias per creazione prodotto con tutti i dettagli (barcode, nome, prezzi, fornitore, categoria, stock).</summary>
        public Task CreateAsync(string barcode, string name, long unitPriceMinor, int purchasePriceMinor, int? supplierId, string supplierName, int? categoryId, string categoryName, decimal stockQty, string articleCode = null, string name2 = null)
            => CreateProductAsync(barcode, name, unitPriceMinor, purchasePriceMinor, supplierId, supplierName, categoryId, categoryName, stockQty, articleCode, name2);

        /// <summary>Alias per aggiornamento completo (barcode, nomi, prezzi, riferimenti e stock).</summary>
        public Task UpdateDetailsAsync(long productId, string barcode, string name, long unitPriceMinor, int purchasePriceMinor, int? supplierId, string supplierName, int? categoryId, string categoryName, decimal stockQty, string articleCode = null, string name2 = null)
            => UpdateProductFullAsync(productId, barcode, name, unitPriceMinor, purchasePriceMinor, supplierId, supplierName, categoryId, categoryName, stockQty, articleCode, name2);

        public async Task UpdateProductFullAsync(long productId, string barcode, string name, long unitPriceMinor, int purchasePriceMinor, int? supplierId, string supplierName, int? categoryId, string categoryName, decimal stockQty, string articleCode = null, string name2 = null, string stockReason = "count_correction", ProductDetailsRow opened = null)
        {
            if (productId <= 0) throw new ArgumentException(PosLocalization.T("products.invalidProductId"));
            SalesReceiptContentPolicy.EnsureValidProductIdentity(barcode, name);
            if (opened != null && opened.Id != productId) throw new ArgumentException(nameof(opened));
            var before = opened ?? await _products.GetDetailsByIdAsync(productId).ConfigureAwait(false);
            if (before == null) throw new InvalidOperationException(PosLocalization.T("products.notFound"));
            var b = (barcode ?? before.Barcode ?? string.Empty).Trim();
            await _products.UpdateLocalArticleAsync(
                BuildLocalUpdateRequest(
                    before,
                    b,
                    name,
                    unitPriceMinor,
                    purchasePriceMinor,
                    supplierId,
                    supplierName,
                    categoryId,
                    categoryName,
                    stockQty,
                    articleCode,
                    name2,
                    stockReason),
                ProductWriteOrigin.LocalUserSave).ConfigureAwait(false);
            // As in the history editor, the scanned line owns its sale price.
            if (string.Equals(before.Barcode, b, StringComparison.Ordinal))
                CatalogEvents.AdvanceRevision();
            else
            {
                CatalogEvents.RaiseCatalogChanged(b);
                CatalogEvents.RaiseCatalogChanged(before.Barcode);
            }
            SignalArticleMutationSync();
            await _audit.AppendAsync(_options, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), AuditActions.ProductUpdate, AuditDetails.Kv(("productId", productId.ToString()), ("barcode", b))).ConfigureAwait(false);
        }

        public async Task<bool> DeleteProductAsync(string barcode)
        {
            if (string.IsNullOrWhiteSpace(barcode)) return false;
            var current = await _products.GetDetailsByBarcodeAsync(barcode.Trim())
                .ConfigureAwait(false);
            if (current == null) return false;
            var write = await _products.SetLocalArticleActiveAsync(
                current.Id,
                false,
                ProductWriteOrigin.LocalUserSave).ConfigureAwait(false);
            var staging = new ProductImageStagingStore();
            foreach (var pair in write.CancelledProductImages)
            {
                try
                {
                    await staging.DeletePairAsync(
                        pair.MainIdentity,
                        pair.ThumbIdentity,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is IOException ||
                    exception is UnauthorizedAccessException)
                {
                    // DB state is already atomic and authoritative. The image
                    // lane's orphan sweep retries this filesystem cleanup.
                }
            }
            CatalogEvents.RaiseCatalogChanged(barcode.Trim());
            SignalArticleMutationSync();
            await _audit.AppendAsync(_options, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), AuditActions.ProductDelete, AuditDetails.Kv(("barcode", barcode))).ConfigureAwait(false);
            return true;
        }

        public async Task SetProductActiveAsync(long productId, bool active)
        {
            if (productId <= 0)
                throw new ArgumentException(PosLocalization.T("products.invalidProductId"));
            var current = await _products.GetDetailsByIdAsync(productId)
                .ConfigureAwait(false);
            if (current == null && !active)
                throw new InvalidOperationException(PosLocalization.T("products.notFound"));
            await _products.SetLocalArticleActiveAsync(
                productId,
                active,
                ProductWriteOrigin.LocalUserSave).ConfigureAwait(false);
            if (current == null)
            {
                current = await _products.GetDetailsByIdAsync(productId)
                    .ConfigureAwait(false);
            }
            if (current == null)
                throw new InvalidOperationException(PosLocalization.T("products.notFound"));
            CatalogEvents.RaiseCatalogChanged(current.Barcode);
            SignalArticleMutationSync();
        }

        private static void SignalArticleMutationSync()
        {
            PosOnlineSyncSignalBus.Signal(
                OnlineSyncLane.ArticleMutationOutbox,
                OnlineSyncLaneTrigger.LocalCommit);
        }

        internal static string ConflictMessage(ArticleEditConflictException conflict)
        {
            var key = conflict.Field switch
            {
                nameof(ProductDetailsRow.Name) => "products.name",
                nameof(ProductDetailsRow.Name2) => "products.secondName",
                nameof(ProductDetailsRow.ArticleCode) => "products.articleCode",
                nameof(ProductDetailsRow.UnitPrice) => "products.salePriceClp",
                nameof(ProductDetailsRow.PurchasePrice) => "products.purchasePrice",
                nameof(ProductDetailsRow.StockQty) => "products.stock",
                nameof(ProductDetailsRow.SupplierId) => "products.supplier",
                nameof(ProductDetailsRow.CategoryId) => "products.category",
                _ => "products.barcode"
            };
            return PosLocalization.F("products.editConflict", PosLocalization.T(key));
        }

        private static LocalArticleUpdateRequest BuildLocalUpdateRequest(
            ProductDetailsRow current,
            string barcode,
            string name,
            long retailPrice,
            int purchasePrice,
            int? supplierId,
            string supplierName,
            int? categoryId,
            string categoryName,
            decimal stockQty,
            string articleCode,
            string name2,
            string stockReason)
        {
            return new LocalArticleUpdateRequest
            {
                Opened = current.Copy(),
                ProductId = current.Id,
                Barcode = barcode,
                PrimaryName = name?.Trim() ?? string.Empty,
                RetailPrice = retailPrice,
                PurchasePrice = purchasePrice,
                SupplierId = supplierId,
                SupplierName = supplierName ?? string.Empty,
                CategoryId = categoryId,
                CategoryName = categoryName ?? string.Empty,
                StockQuantity = stockQty,
                ItemNumber = articleCode,
                SecondaryName = name2,
                StockReason = stockReason,
                OccurredAt = DateTimeOffset.UtcNow
            };
        }
    }
}

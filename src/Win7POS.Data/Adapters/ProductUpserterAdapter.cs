using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using Dapper;
using Microsoft.Data.Sqlite;
using Win7POS.Core.Import;
using Win7POS.Core.Models;
using Win7POS.Data.Import;
using Win7POS.Data.Repositories;

namespace Win7POS.Data.Adapters
{
    public sealed class ProductUpserterAdapter : IProductUpserter
    {
        internal IReadOnlyDictionary<string, ProductSnapshot> Baseline { get; set; }
        internal ISet<string> RestoredHistory { get; set; }

        private readonly Dictionary<int, string> _supplierNames = new Dictionary<int, string>();
        private readonly Dictionary<int, string> _categoryNames = new Dictionary<int, string>();

        private readonly ProductRepository _products;
        private readonly SqliteConnection _conn;
        private readonly SqliteTransaction _tx;
        private readonly CategorySupplierResolver _resolver;

        public ProductUpserterAdapter(ProductRepository products)
        {
            _products = products;
        }

        public ProductUpserterAdapter(SqliteConnection conn, SqliteTransaction tx, CategorySupplierResolver resolver = null)
        {
            _conn = conn;
            _tx = tx;
            _resolver = resolver;
        }

        public async Task<UpsertOutcome> UpsertAsync(Product product)
        {
            Product existing;
            if (_conn != null)
            {
                existing = await _conn.QuerySingleOrDefaultAsync<Product>(
                    "SELECT id, barcode, name, unitPrice FROM products WHERE barcode = @barcode",
                    new { barcode = product.Barcode },
                    _tx).ConfigureAwait(false);

                var updated = await _conn.ExecuteAsync(@"
UPDATE products
SET name = @Name, unitPrice = @UnitPrice
WHERE barcode = @Barcode", product, _tx).ConfigureAwait(false);
                if (updated == 0)
                {
                    await _conn.ExecuteScalarAsync<long>(@"
INSERT INTO products(barcode, name, unitPrice)
VALUES(@Barcode, @Name, @UnitPrice);
SELECT last_insert_rowid();", product, _tx).ConfigureAwait(false);
                }
            }
            else
            {
                existing = await _products.GetByBarcodeAsync(product.Barcode).ConfigureAwait(false);
                await _products.UpsertAsync(
                    product,
                    ProductWriteOrigin.SupplierImportApply).ConfigureAwait(false);
            }

            return existing == null ? UpsertOutcome.Inserted : UpsertOutcome.Updated;
        }

        /// <summary>Upsert prodotto + product_meta. Risolve supplier_id/category_id via resolver se presente. Usato da Import CSV e XLSX unificato.</summary>
        public async Task<UpsertOutcome> UpsertAsync(ImportRow row)
        {
            if (row == null) throw new ArgumentNullException(nameof(row));
            if (_conn == null)
            {
                await CatalogMutationGate.Instance.WaitAsync().ConfigureAwait(false);
                try
                {
                    using (var connection = _products.Factory.Open())
                    using (var transaction = connection.BeginTransaction())
                    {
                        var resolver = new CategorySupplierResolver(connection, transaction, null, null);
                        var outcome = await new ProductUpserterAdapter(connection, transaction, resolver)
                            .UpsertAsync(row).ConfigureAwait(false);
                        transaction.Commit();
                        return outcome;
                    }
                }
                finally { CatalogMutationGate.Instance.Release(); }
            }

            var barcode = row.Barcode.Trim();
            ProductSnapshot old;
            if (Baseline != null) Baseline.TryGetValue(barcode, out old);
            else old = await new ProductSnapshotLookupAdapter(_conn, _tx).GetByBarcodeAsync(barcode).ConfigureAwait(false);
            if (old != null && (!old.Active || old.Barcode != barcode))
                throw new InvalidOperationException("Catalog identity unavailable.");
            var name = string.IsNullOrWhiteSpace(row.Name) ? old?.Name : row.Name;
            var unitPrice = row.HasPrice ? row.UnitPrice : old?.UnitPrice ?? throw new InvalidOperationException("Missing price.");
            if (string.IsNullOrWhiteSpace(name) || unitPrice < 0 || row.Cost < 0 || row.Stock < 0)
                throw new InvalidOperationException("Invalid product values.");

            var supplierId = row.SupplierId;
            var categoryId = row.CategoryId;
            var supplierName = row.SupplierName;
            var categoryName = row.CategoryName;
            if (supplierId.HasValue)
                supplierName = await ReferenceNameAsync(supplierId.Value, supplierName, true).ConfigureAwait(false);
            if (categoryId.HasValue)
                categoryName = await ReferenceNameAsync(categoryId.Value, categoryName, false).ConfigureAwait(false);
            if (_resolver != null)
            {
                if (!supplierId.HasValue && !string.IsNullOrWhiteSpace(row.SupplierName))
                    supplierId = row.SupplierName == old?.SupplierName && old.SupplierId.HasValue
                        ? old.SupplierId : await _resolver.GetOrCreateSupplierIdAsync(row.SupplierName).ConfigureAwait(false);
                if (!categoryId.HasValue && !string.IsNullOrWhiteSpace(row.CategoryName))
                    categoryId = row.CategoryName == old?.CategoryName && old.CategoryId.HasValue
                        ? old.CategoryId : await _resolver.GetOrCreateCategoryIdAsync(row.CategoryName).ConfigureAwait(false);
            }

            if (old == null || name != old.Name || unitPrice != old.UnitPrice)
            {
                SqliteWorkMetrics.ProductCommand();
                await _conn.ExecuteAsync(@"
INSERT INTO products(barcode,name,unitPrice) VALUES(@barcode,@name,@unitPrice)
ON CONFLICT(barcode) DO UPDATE SET name=excluded.name, unitPrice=excluded.unitPrice",
                    new { barcode, name, unitPrice }, _tx).ConfigureAwait(false);
            }

            if (old == null || row.Cost.HasValue || row.Stock.HasValue || !string.IsNullOrWhiteSpace(row.ArticleCode) ||
                !string.IsNullOrWhiteSpace(row.Name2) || supplierId.HasValue || categoryId.HasValue ||
                !string.IsNullOrWhiteSpace(row.SupplierName) || !string.IsNullOrWhiteSpace(row.CategoryName))
            {
                SqliteWorkMetrics.ProductCommand();
                await _conn.ExecuteAsync(@"
INSERT INTO product_meta(barcode,article_code,name2,purchase_price,purchase_old,retail_old,
                         supplier_id,supplier_name,category_id,category_name,stock_qty)
VALUES(@barcode,@ArticleCode,@Name2,coalesce(@Cost,0),coalesce(@PurchaseOld,0),coalesce(@RetailOld,0),
       @supplierId,@SupplierName,@categoryId,@CategoryName,coalesce(@Stock,0))
ON CONFLICT(barcode) DO UPDATE SET
 article_code=coalesce(nullif(@ArticleCode,''),article_code), name2=coalesce(nullif(@Name2,''),name2),
 purchase_price=coalesce(@Cost,purchase_price), stock_qty=coalesce(@Stock,stock_qty),
 supplier_id=coalesce(@supplierId,supplier_id), supplier_name=coalesce(nullif(@SupplierName,''),supplier_name),
 category_id=coalesce(@categoryId,category_id), category_name=coalesce(nullif(@CategoryName,''),category_name)",
                    new { barcode, row.ArticleCode, row.Name2, row.Cost, row.PurchaseOld, row.RetailOld,
                        supplierId, SupplierName = supplierName, categoryId, CategoryName = categoryName, row.Stock }, _tx).ConfigureAwait(false);
            }

            var changedAt = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
            if (row.Cost.HasValue && old?.Cost != row.Cost && (old != null || RestoredHistory?.Contains(barcode + ":purchase") != true))
                await InsertPriceHistoryAsync(barcode, changedAt, "purchase", old?.Cost, row.Cost.Value).ConfigureAwait(false);
            if (old?.UnitPrice != unitPrice && (old != null || RestoredHistory?.Contains(barcode + ":retail") != true))
                await InsertPriceHistoryAsync(barcode, changedAt, "retail", old?.UnitPrice, unitPrice).ConfigureAwait(false);
            return old == null ? UpsertOutcome.Inserted : UpsertOutcome.Updated;
        }

        // Workbook IDs are local to the exporting database. Never bind a product to
        // a different name, a deleted row or a remote identity by numeric ID.
        private async Task<string> ReferenceNameAsync(int id, string supplied, bool supplier)
        {
            var names = supplier ? _supplierNames : _categoryNames;
            if (!names.TryGetValue(id, out var name))
            {
                name = await _conn.ExecuteScalarAsync<string>(supplier
                    ? "SELECT name FROM suppliers WHERE id=@id AND is_active=1 AND remote_supplier_id IS NULL AND remote_deleted_at IS NULL"
                    : "SELECT name FROM categories WHERE id=@id AND is_active=1 AND remote_category_id IS NULL AND remote_deleted_at IS NULL",
                    new { id }, _tx).ConfigureAwait(false);
                names[id] = name;
            }
            if (string.IsNullOrWhiteSpace(name) || !string.Equals(CategorySupplierResolver.Normalize(supplied),
                    CategorySupplierResolver.Normalize(name), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException((supplier ? "SupplierId" : "CategoryId") + " / " + id);
            return name;
        }

        private Task InsertPriceHistoryAsync(string barcode, string changedAt, string type, long? oldPrice, long newPrice)
        {
            SqliteWorkMetrics.ProductCommand();
            return _conn.ExecuteAsync(@"
INSERT INTO product_price_history(barcode, timestamp, type, old_price, new_price, source)
VALUES(@barcode, @changedAt, @type, @oldPrice, @newPrice, 'IMPORT')",
                new { barcode, changedAt, type, oldPrice, newPrice },
                _tx);
        }
    }
}

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using Win7POS.Core.Import;
using Win7POS.Data.Repositories;

namespace Win7POS.Data.Adapters
{
    public sealed class ProductSnapshotLookupAdapter : IProductSnapshotLookup
    {
        private readonly ProductRepository _products;
        private readonly SqliteConnection _conn;
        private readonly SqliteTransaction _tx;

        public ProductSnapshotLookupAdapter(ProductRepository products)
        {
            _products = products;
        }

        public ProductSnapshotLookupAdapter(SqliteConnection conn, SqliteTransaction tx)
        {
            _conn = conn;
            _tx = tx;
        }

        public async Task<ProductSnapshot> GetByBarcodeAsync(string barcode)
        {
            var rows = await GetByBarcodesAsync(new[] { barcode }).ConfigureAwait(false);
            return rows.TryGetValue(barcode, out var item) ? item : null;
        }

        public async Task<IReadOnlyDictionary<string, ProductSnapshot>> GetByBarcodesAsync(IEnumerable<string> barcodes)
        {
            if (_conn == null)
            {
                using (var connection = _products.Factory.Open())
                    return await new ProductSnapshotLookupAdapter(connection, null).GetByBarcodesAsync(barcodes).ConfigureAwait(false);
            }

            var list = (barcodes ?? Enumerable.Empty<string>()).Where(b => !string.IsNullOrWhiteSpace(b))
                .Select(b => b.Trim()).Distinct(System.StringComparer.OrdinalIgnoreCase).ToList();
            var result = new Dictionary<string, ProductSnapshot>(System.StringComparer.OrdinalIgnoreCase);
            const int batch = 400;
            for (int i = 0; i < list.Count; i += batch)
            {
                var keys = list.GetRange(i, System.Math.Min(batch, list.Count - i));
                SqliteWorkMetrics.ProductCommand();
                var rows = await _conn.QueryAsync<ProductSnapshot>(@"
SELECT p.id,p.barcode,p.name,p.unitPrice,p.remote_product_id RemoteId,
       (p.is_active=1 AND p.remote_deleted_at IS NULL) Active,
       m.article_code ArticleCode,m.name2,m.purchase_price Cost,m.stock_qty Stock,
       m.purchase_old PurchaseOld,m.retail_old RetailOld,
       m.supplier_id SupplierId,m.supplier_name SupplierName,m.category_id CategoryId,m.category_name CategoryName
FROM products p LEFT JOIN product_meta m ON m.barcode=p.barcode
WHERE p.barcode COLLATE NOCASE IN @keys", new { keys }, _tx).ConfigureAwait(false);
                foreach (var item in rows)
                {
                    if (result.ContainsKey(item.Barcode))
                        throw new System.InvalidOperationException("Ambiguous catalog barcode: " + item.Barcode);
                    result.Add(item.Barcode, item);
                }
            }
            return result;
        }
    }
}

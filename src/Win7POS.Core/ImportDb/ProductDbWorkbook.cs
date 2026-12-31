using System;
using System.Collections.Generic;

namespace Win7POS.Core.ImportDb
{
    public sealed class ProductDbWorkbook
    {
        public bool HasSuppliersSheet { get; set; }
        public bool HasCategoriesSheet { get; set; }
        public bool HasPriceHistorySheet { get; set; }
        public IReadOnlyList<ProductRow> Products { get; set; } = Array.Empty<ProductRow>();
        public IReadOnlyList<SupplierRow> Suppliers { get; set; } = Array.Empty<SupplierRow>();
        public IReadOnlyList<CategoryRow> Categories { get; set; } = Array.Empty<CategoryRow>();
        public IReadOnlyList<PriceHistoryRow> PriceHistory { get; set; } = Array.Empty<PriceHistoryRow>();
    }

    public sealed class ProductRow
    {
        public int LineNumber { get; set; }
        public bool HasRetailPrice { get; set; } = true;
        public bool HasPurchasePrice { get; set; } = true;
        public bool HasStock { get; set; } = true;
        public string Barcode { get; set; } = string.Empty;
        public string ArticleCode { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Name2 { get; set; } = string.Empty;
        public int PurchasePrice { get; set; }
        public long RetailPrice { get; set; }
        public int PurchaseOld { get; set; }
        public long RetailOld { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public int? SupplierId { get; set; }
        public string CategoryName { get; set; } = string.Empty;
        public int? CategoryId { get; set; }
        public decimal StockQty { get; set; }
    }

    public sealed class SupplierRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    public sealed class CategoryRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    public sealed class PriceHistoryRow
    {
        public string ProductBarcode { get; set; } = string.Empty;
        public string Timestamp { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public long? OldPrice { get; set; }
        public long NewPrice { get; set; }
        public string Source { get; set; } = string.Empty;
    }
}

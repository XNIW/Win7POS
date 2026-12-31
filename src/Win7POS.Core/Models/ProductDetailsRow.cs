namespace Win7POS.Core.Models
{
    /// <summary>
    /// DTO for product search with joined product_meta (article_code, purchase_price, supplier, category, stock, etc.)
    /// </summary>
    public sealed class ProductDetailsRow
    {
        public ProductDetailsRow Copy() => (ProductDetailsRow)MemberwiseClone();
        public long Id { get; set; }
        public string Barcode { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public long UnitPrice { get; set; }
        public bool IsActive { get; set; } = true;
        public bool HasMeta { get; set; } = true;

        // from product_meta (nullable when no meta)
        public string ArticleCode { get; set; } = string.Empty;
        public string Name2 { get; set; } = string.Empty;
        public int PurchaseOld { get; set; }
        public long RetailOld { get; set; }
        public int PurchasePrice { get; set; }
        public decimal StockQty { get; set; }
        public int? SupplierId { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public int? CategoryId { get; set; }
        public string CategoryName { get; set; } = string.Empty;
        public string RemoteProductId { get; set; }
        public string PrimaryImageVersionId { get; set; }
        public string PrimaryImageUpdatedAt { get; set; }
    }
}

namespace Win7POS.Core.Import
{
    public sealed class ProductSnapshot
    {
        public long Id { get; set; }
        public string RemoteId { get; set; }
        public bool Active { get; set; } = true;
        public string ArticleCode { get; set; }
        public string Name2 { get; set; }
        public int Cost { get; set; }
        public decimal Stock { get; set; }
        public int? SupplierId { get; set; }
        public string SupplierName { get; set; }
        public int? CategoryId { get; set; }
        public string CategoryName { get; set; }
        public int PurchaseOld { get; set; }
        public long RetailOld { get; set; }

        public bool Matches(ProductSnapshot other) => other != null && Id == other.Id &&
            RemoteId == other.RemoteId && Active == other.Active && Barcode == other.Barcode &&
            Name == other.Name && UnitPrice == other.UnitPrice && ArticleCode == other.ArticleCode &&
            Name2 == other.Name2 && Cost == other.Cost && Stock == other.Stock &&
            SupplierId == other.SupplierId && SupplierName == other.SupplierName &&
            CategoryId == other.CategoryId && CategoryName == other.CategoryName &&
            PurchaseOld == other.PurchaseOld && RetailOld == other.RetailOld;

        public string Barcode { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public long UnitPrice { get; set; }
    }
}

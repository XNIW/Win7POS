namespace Win7POS.Core.Import
{
    public sealed class ImportDiffItem
    {
        public int LineNumber { get; set; }
        public string Details { get; set; } = "";
        public string Barcode { get; set; } = string.Empty;
        public string IncomingName { get; set; } = string.Empty;
        public long IncomingPrice { get; set; }
        public string ExistingName { get; set; } = string.Empty;
        public long? ExistingPrice { get; set; }
        public ImportDiffKind Kind { get; set; }
    }
}

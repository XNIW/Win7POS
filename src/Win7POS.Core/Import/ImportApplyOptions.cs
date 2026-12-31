namespace Win7POS.Core.Import
{
    public sealed class ImportApplyOptions
    {
        public ImportApplyOptions Copy() => (ImportApplyOptions)MemberwiseClone();
        public bool SameFields(ImportApplyOptions other) => other != null &&
            InsertNew == other.InsertNew && UpdatePrice == other.UpdatePrice && UpdateName == other.UpdateName &&
            UpdateCost == other.UpdateCost && UpdateStock == other.UpdateStock && UpdateDetails == other.UpdateDetails;

        public bool DryRun { get; set; }
        public bool InsertNew { get; set; } = true;
        public bool UpdatePrice { get; set; } = true;
        public bool UpdateCost { get; set; }
        public bool UpdateStock { get; set; }
        public bool UpdateDetails { get; set; }
        public bool UpdateName { get; set; }
    }
}

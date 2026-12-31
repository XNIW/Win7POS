using System.Collections.Generic;

namespace Win7POS.Core.Import
{
    public sealed class ImportDiffResult
    {
        public IReadOnlyDictionary<string, ProductSnapshot> Baseline { get; set; }
        public ImportDiffSummary Summary { get; } = new ImportDiffSummary();
        public List<ImportDiffItem> Items { get; } = new List<ImportDiffItem>();
    }
}

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Win7POS.Core.Import
{
    public sealed class ImportDiffer
    {
        private readonly IProductSnapshotLookup _lookup;

        public ImportDiffer(IProductSnapshotLookup lookup)
        {
            _lookup = lookup ?? throw new ArgumentNullException(nameof(lookup));
        }

        public async Task<ImportDiffResult> DiffAsync(IEnumerable<ImportRow> rows, int previewTake = 20, ImportApplyOptions options = null)
        {
            var result = new ImportDiffResult();
            if (rows == null) return result;
            if (previewTake < 0) previewTake = 0;

            var rowList = new List<ImportRow>();
            var barcodesToLookup = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (row != null && !string.IsNullOrWhiteSpace(row.Barcode) && row.UnitPrice >= 0)
                    barcodesToLookup.Add(row.Barcode.Trim());
                rowList.Add(row);
            }

            var existingByBarcode = barcodesToLookup.Count > 0
                ? await _lookup.GetByBarcodesAsync(barcodesToLookup)
                : new Dictionary<string, ProductSnapshot>();

            result.Baseline = existingByBarcode;
            var all = new List<ImportDiffItem>();
            foreach (var row in rowList)
            {
                var item = Describe(row, result.Baseline, options);
                Count(result.Summary, item.Kind);
                // The interactive preview is paged in file order. CLI retains its priority ordering.
                if (options == null || all.Count < previewTake) all.Add(item);
            }

            if (options != null)
            {
                result.Items.AddRange(all);
                return result;
            }

            all.Sort((a, b) =>
            {
                var k = KindPriority(a.Kind).CompareTo(KindPriority(b.Kind));
                if (k != 0) return k;
                return string.CompareOrdinal(a.Barcode ?? string.Empty, b.Barcode ?? string.Empty);
            });
            for (var i = 0; i < all.Count && i < previewTake; i++)
                result.Items.Add(all[i]);

            return result;
        }

        public static ImportDiffItem Describe(ImportRow row, IReadOnlyDictionary<string, ProductSnapshot> baseline,
            ImportApplyOptions options)
        {
            var item = new ImportDiffItem { Kind = ImportDiffKind.InvalidRow, LineNumber = row?.LineNumber ?? 0,
                Barcode = row?.Barcode?.Trim() ?? "", IncomingName = row?.Name ?? "", IncomingPrice = row?.UnitPrice ?? 0 };
            if (row == null || item.Barcode.Length == 0 || row.UnitPrice < 0 || row.Cost < 0 || row.Stock < 0) return item;
            if (!baseline.TryGetValue(item.Barcode, out var existing))
            {
                if (options?.InsertNew == false) item.Kind = ImportDiffKind.NoChange;
                else if (row.HasPrice && !string.IsNullOrWhiteSpace(row.Name)) item.Kind = ImportDiffKind.NewProduct;
                return item;
            }
            item.ExistingName = existing.Name;
            item.ExistingPrice = existing.UnitPrice;
            if (!existing.Active || existing.Barcode != item.Barcode) return item;
            var next = options == null ? row : SelectUpdates(existing, row, options);
            item.Kind = ResolveKind(existing, next);
            item.IncomingName = next.Name;
            item.IncomingPrice = next.UnitPrice;
            return item;
        }

        // Non-empty supplied fields only. An absent value never instructs an erase.
        public static ImportRow SelectUpdates(ProductSnapshot old, ImportRow row, ImportApplyOptions options)
        {
            var details = options.UpdateDetails;
            return new ImportRow
            {
                Barcode = old.Barcode, LineNumber = row.LineNumber,
                Name = options.UpdateName && !string.IsNullOrWhiteSpace(row.Name) ? row.Name : old.Name,
                UnitPrice = options.UpdatePrice && row.HasPrice ? row.UnitPrice : old.UnitPrice,
                Cost = options.UpdateCost ? row.Cost : null,
                Stock = options.UpdateStock ? row.Stock : null,
                ArticleCode = details ? row.ArticleCode : null,
                Name2 = details ? row.Name2 : null,
                SupplierName = details ? row.SupplierName : null,
                SupplierId = details ? row.SupplierId : null,
                CategoryName = details ? row.CategoryName : null,
                CategoryId = details ? row.CategoryId : null
            };
        }

        private static bool Changed(string value, string old) => !string.IsNullOrWhiteSpace(value) && value != old;

        public static ImportDiffKind ResolveKind(ProductSnapshot existing, ImportRow incoming)
        {
            if (existing == null) return ImportDiffKind.NewProduct;
            var sameName = !Changed(incoming.Name, existing.Name) &&
                !Changed(incoming.Name2, existing.Name2) && !Changed(incoming.ArticleCode, existing.ArticleCode) &&
                !Changed(incoming.SupplierName, existing.SupplierName) && !Changed(incoming.CategoryName, existing.CategoryName) &&
                (!incoming.SupplierId.HasValue || incoming.SupplierId == existing.SupplierId) &&
                (!incoming.CategoryId.HasValue || incoming.CategoryId == existing.CategoryId) &&
                (!incoming.Stock.HasValue || incoming.Stock == existing.Stock);
            var samePrice = (!incoming.HasPrice || existing.UnitPrice == incoming.UnitPrice) &&
                (!incoming.Cost.HasValue || incoming.Cost == existing.Cost);
            if (sameName && samePrice) return ImportDiffKind.NoChange;
            if (!sameName && !samePrice) return ImportDiffKind.UpdateBoth;
            if (!sameName) return ImportDiffKind.UpdateName;
            return ImportDiffKind.UpdatePrice;
        }

        private static void Count(ImportDiffSummary summary, ImportDiffKind kind)
        {
            switch (kind)
            {
                case ImportDiffKind.NewProduct: summary.NewProduct += 1; break;
                case ImportDiffKind.UpdatePrice: summary.UpdatePrice += 1; break;
                case ImportDiffKind.UpdateName: summary.UpdateName += 1; break;
                case ImportDiffKind.UpdateBoth: summary.UpdateBoth += 1; break;
                case ImportDiffKind.NoChange: summary.NoChange += 1; break;
                case ImportDiffKind.InvalidRow: summary.InvalidRow += 1; break;
            }
        }

        private static int KindPriority(ImportDiffKind kind)
        {
            switch (kind)
            {
                case ImportDiffKind.NewProduct: return 1;
                case ImportDiffKind.UpdatePrice: return 2;
                case ImportDiffKind.UpdateName: return 3;
                case ImportDiffKind.UpdateBoth: return 4;
                case ImportDiffKind.NoChange: return 5;
                case ImportDiffKind.InvalidRow: return 6;
                default: return 99;
            }
        }
    }
}

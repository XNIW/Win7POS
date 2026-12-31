using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;

namespace Win7POS.Core.Import
{
    public sealed class ImportApplier
    {
        private readonly IProductUpserter _upserter;
        private readonly IProductSnapshotLookup _lookup;

        public ImportApplier(IProductUpserter upserter, IProductSnapshotLookup lookup)
        {
            _upserter = upserter ?? throw new ArgumentNullException(nameof(upserter));
            _lookup = lookup ?? throw new ArgumentNullException(nameof(lookup));
        }

        public async Task<ImportApplyResult> ApplyAsync(IEnumerable<ImportRow> rows, ImportApplyOptions options,
            CancellationToken token = default, IReadOnlyDictionary<string, ProductSnapshot> baseline = null)
        {
            var result = new ImportApplyResult();
            if (rows == null) return result;
            options = options ?? new ImportApplyOptions();

            var input = rows as IReadOnlyList<ImportRow> ?? rows.ToArray();
            var existing = baseline ?? await _lookup.GetByBarcodesAsync(input.Where(r => r != null)
                .Select(r => r.Barcode)).ConfigureAwait(false);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in input)
            {
                token.ThrowIfCancellationRequested();
                var barcode = row?.Barcode?.Trim();
                if (string.IsNullOrEmpty(barcode) || row.UnitPrice < 0 || row.Cost < 0 || row.Stock < 0 || !seen.Add(barcode))
                {
                    result.Skipped++;
                    continue;
                }
                existing.TryGetValue(barcode, out var old);
                if (old == null && !options.InsertNew) { result.Skipped++; continue; }
                if (old == null && (!row.HasPrice || string.IsNullOrWhiteSpace(row.Name)) ||
                    old != null && (!old.Active || old.Barcode != barcode))
                    throw new InvalidOperationException("Invalid product at row " + row.LineNumber);
                var next = old == null ? row : ImportDiffer.SelectUpdates(old, row, options);
                if (ImportDiffer.ResolveKind(old, next) == ImportDiffKind.NoChange)
                {
                    result.NoChange++;
                    continue;
                }
                if (!options.DryRun)
                {
                    try { await _upserter.UpsertAsync(next).ConfigureAwait(false); }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        throw new InvalidOperationException("Product row " + row.LineNumber + ": " + ex.Message, ex);
                    }
                }
                if (old == null) result.AppliedInserted++;
                else result.AppliedUpdated++;
                result.ChangedBarcodes.Add(barcode);
            }

            return result;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Win7POS.Core.Import;
using Win7POS.Core.ImportDb;
using Win7POS.Data.Adapters;
using Win7POS.Data.Repositories;

namespace Win7POS.Data.Import
{
    public sealed class ImportPreviewChangedException : InvalidOperationException { }

    public sealed class ProductImportApplyService
    {
        private readonly SqliteConnectionFactory _factory;

        public ProductImportApplyService(SqliteConnectionFactory factory)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        }

        public async Task<ImportApplyResult> ApplyAsync(
            IReadOnlyList<ImportRow> rows,
            ImportApplyOptions options,
            IReadOnlyList<SupplierRow> dedicatedSuppliers = null,
            IReadOnlyList<CategoryRow> dedicatedCategories = null,
            IReadOnlyList<PriceHistoryRow> priceHistoryRows = null,
            ImportDiffResult expected = null,
            CancellationToken cancellationToken = default)
        {
            var fields = options?.Copy() ?? new ImportApplyOptions();
            await CatalogMutationGate.Instance.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await ApplyBatchAsync(rows, fields, dedicatedSuppliers, dedicatedCategories,
                    priceHistoryRows, expected, cancellationToken).ConfigureAwait(false);
            }
            finally { CatalogMutationGate.Instance.Release(); }
        }

        public static bool TryDescribeWriteFailure(Exception failure, out string context, out int code)
        {
            code = 0;
            context = (failure?.Message ?? "").Split(':')[0];
            if (!(failure?.InnerException is Microsoft.Data.Sqlite.SqliteException sql) ||
                !(context.StartsWith("PriceHistory ", StringComparison.Ordinal) ||
                  context.StartsWith("Product row ", StringComparison.Ordinal))) return false;
            code = sql.SqliteExtendedErrorCode;
            return true;
        }

        private async Task<ImportApplyResult> ApplyBatchAsync(
            IReadOnlyList<ImportRow> rows, ImportApplyOptions options,
            IReadOnlyList<SupplierRow> dedicatedSuppliers, IReadOnlyList<CategoryRow> dedicatedCategories,
            IReadOnlyList<PriceHistoryRow> priceHistoryRows, ImportDiffResult expected,
            CancellationToken cancellationToken)
        {
            rows = rows ?? Array.Empty<ImportRow>();
            cancellationToken.ThrowIfCancellationRequested();
            using (var conn = _factory.Open())
            using (var tx = conn.BeginTransaction())
            {
                try
                {
                    var lookup = new ProductSnapshotLookupAdapter(conn, tx);
                    var current = await lookup.GetByBarcodesAsync(rows.Select(r => r.Barcode)).ConfigureAwait(false);
                    if (expected != null && (expected.Baseline == null || current.Count != expected.Baseline.Count ||
                        expected.Baseline.Any(pair => !current.TryGetValue(pair.Key, out var item) || !pair.Value.Matches(item))))
                        throw new ImportPreviewChangedException();

                    var usableSuppliers = (dedicatedSuppliers ?? Array.Empty<SupplierRow>())
                        .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Name))
                        .ToList();
                    var usableCategories = (dedicatedCategories ?? Array.Empty<CategoryRow>())
                        .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Name))
                        .ToList();

                    await EnsureDedicatedRowsDoNotTargetRemoteIdentitiesAsync(
                        conn,
                        tx,
                        "suppliers",
                        "remote_supplier_id",
                        usableSuppliers.Select(row => row.Id)).ConfigureAwait(false);
                    await EnsureDedicatedRowsDoNotTargetRemoteIdentitiesAsync(
                        conn,
                        tx,
                        "categories",
                        "remote_category_id",
                        usableCategories.Select(row => row.Id)).ConfigureAwait(false);

                    var details = rows.Where(row => current.ContainsKey(row.Barcode)
                        ? options.UpdateDetails : options.InsertNew);
                    var supplierOverwrites = await CountSheetNameOverwritesAsync(conn, tx, "suppliers", usableSuppliers.Select(r => new IdNamePair
                    {
                        Id = r.Id,
                        Name = CategorySupplierResolver.Normalize(r.Name)
                    }), details.Select(row => new IdNamePair { Id = row.SupplierId ?? 0, Name = row.SupplierName })).ConfigureAwait(false);
                    var categoryOverwrites = await CountSheetNameOverwritesAsync(conn, tx, "categories", usableCategories.Select(r => new IdNamePair
                    {
                        Id = r.Id,
                        Name = CategorySupplierResolver.Normalize(r.Name)
                    }), details.Select(row => new IdNamePair { Id = row.CategoryId ?? 0, Name = row.CategoryName })).ConfigureAwait(false);

                    if (supplierOverwrites + categoryOverwrites != 0)
                        throw new InvalidOperationException("Catalog ID conflicts with an existing name.");

                    // Run exactly the same SQL for simulation, then roll back the transaction.
                    if (usableSuppliers.Count > 0)
                    {
                        foreach (var r in usableSuppliers)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            await conn.ExecuteAsync(
                                @"INSERT INTO suppliers(id, name, is_active)
VALUES(@Id, @Name, 1)
ON CONFLICT(id) DO NOTHING;",
                                new { r.Id, r.Name },
                                tx).ConfigureAwait(false);
                        }
                    }

                    if (usableCategories.Count > 0)
                    {
                        foreach (var r in usableCategories)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            await conn.ExecuteAsync(
                                @"INSERT INTO categories(id, name, is_active)
VALUES(@Id, @Name, 1)
ON CONFLICT(id) DO NOTHING;",
                                new { r.Id, r.Name },
                                tx).ConfigureAwait(false);
                        }
                    }

                    var resolver = new CategorySupplierResolver(conn, tx, usableSuppliers, usableCategories);
                    var upserter = new ProductUpserterAdapter(conn, tx, resolver)
                    {
                        Baseline = current,
                        RestoredHistory = new HashSet<string>((priceHistoryRows ?? Array.Empty<PriceHistoryRow>())
                            .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Timestamp))
                            .Select(r => r.ProductBarcode + ":" + r.Type))
                    };
                    var applier = new ImportApplier(upserter, lookup);
                    var write = options.Copy();
                    write.DryRun = false;
                    var result = await applier.ApplyAsync(rows, write, cancellationToken, current).ConfigureAwait(false);
                    var priceHistory = await InsertPriceHistoryAsync(conn, tx, priceHistoryRows, cancellationToken).ConfigureAwait(false);
                    result.PriceHistoryDuplicates = priceHistory.Duplicates;
                    result.PriceHistoryInserted = priceHistory.Inserted;
                    result.PriceHistorySkipped = priceHistory.Skipped;
                    result.SuppliersFromSheet = resolver.SuppliersFromSheet;
                    result.SuppliersFromDb = resolver.SuppliersFromDb;
                    result.SuppliersCreated = resolver.SuppliersCreated;
                    result.CategoriesFromSheet = resolver.CategoriesFromSheet;
                    result.CategoriesFromDb = resolver.CategoriesFromDb;
                    result.CategoriesCreated = resolver.CategoriesCreated;
                    result.SupplierNameOverwrittenCount = supplierOverwrites;
                    result.CategoryNameOverwrittenCount = categoryOverwrites;

                    cancellationToken.ThrowIfCancellationRequested();
                    if (options.DryRun) tx.Rollback();
                    else tx.Commit();
                    return result;
                }
                catch
                {
                    try { tx.Rollback(); } catch { }
                    throw;
                }
            }
        }

        private static async Task<PriceHistoryInsertResult> InsertPriceHistoryAsync(
            Microsoft.Data.Sqlite.SqliteConnection conn,
            Microsoft.Data.Sqlite.SqliteTransaction tx,
            IReadOnlyList<PriceHistoryRow> rows, CancellationToken token)
        {
            var result = new PriceHistoryInsertResult();
            if (rows == null || rows.Count == 0) return result;

            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(row?.ProductBarcode) || string.IsNullOrWhiteSpace(row.Timestamp))
                {
                    result.Skipped++;
                    continue;
                }

                try
                {
                    var affected = await conn.ExecuteAsync(@"
INSERT INTO product_price_history(barcode, timestamp, type, old_price, new_price, source)
SELECT @Barcode, @Timestamp, @Type, @OldPrice, @NewPrice, @Source
WHERE EXISTS(SELECT 1 FROM products WHERE barcode=@Barcode)
ON CONFLICT(barcode,timestamp,type,new_price,coalesce(source,'')) DO NOTHING",
                        new
                        {
                            Barcode = row.ProductBarcode,
                            Timestamp = row.Timestamp,
                            Type = string.IsNullOrWhiteSpace(row.Type) ? "retail" : row.Type,
                            OldPrice = row.OldPrice,
                            NewPrice = row.NewPrice,
                            Source = string.IsNullOrWhiteSpace(row.Source) ? "IMPORT" : row.Source
                        }, tx).ConfigureAwait(false);

                    if (affected > 0) result.Inserted++;
                    else if (await conn.ExecuteScalarAsync<int>("SELECT EXISTS(SELECT 1 FROM products WHERE barcode=@ProductBarcode)", row, tx).ConfigureAwait(false) == 1)
                        result.Duplicates++;
                    else result.Skipped++;
                }
                catch (Microsoft.Data.Sqlite.SqliteException ex)
                {
                    throw new InvalidOperationException("PriceHistory " + row.ProductBarcode + ": " + ex.Message, ex);
                }
            }

            return result;
        }

        private static async Task<int> CountSheetNameOverwritesAsync(
            Microsoft.Data.Sqlite.SqliteConnection conn,
            Microsoft.Data.Sqlite.SqliteTransaction tx,
            string tableName,
            IEnumerable<IdNamePair> rows, IEnumerable<IdNamePair> references)
        {
            if (!string.Equals(tableName, "suppliers", StringComparison.Ordinal) &&
                !string.Equals(tableName, "categories", StringComparison.Ordinal))
            {
                throw new ArgumentOutOfRangeException(nameof(tableName));
            }

            var finalById = new Dictionary<int, string>();
            foreach (var row in rows ?? Enumerable.Empty<IdNamePair>())
            {
                if (row == null) continue;
                var normalized = CategorySupplierResolver.Normalize(row.Name);
                if (normalized.Length == 0) continue;
                if (row.Id <= 0 || (finalById.TryGetValue(row.Id, out var other) &&
                    !string.Equals(other, normalized, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Conflicting " + tableName + " ID " + row.Id);
                finalById[row.Id] = normalized;
            }

            if (finalById.Count == 0) return 0;

            var existingRows = await conn.QueryAsync<IdNamePair>(
                "SELECT id AS Id, name AS Name, is_active = 0 OR remote_deleted_at IS NOT NULL AS Inactive FROM " + tableName + " WHERE id IN @ids",
                new { ids = finalById.Keys.ToArray() },
                tx).ConfigureAwait(false);

            // The name resolver can use sheet IDs directly. Reject both ID and
            // name-only references, while leaving unused disabled rows untouched.
            var inactive = existingRows.Where(row => row.Inactive).ToList();
            if (inactive.Count > 0)
            {
                var ids = new HashSet<int>(inactive.Select(row => row.Id));
                var names = new HashSet<string>(inactive.Select(row => CategorySupplierResolver.Normalize(row.Name)),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var reference in references)
                {
                    if (ids.Contains(reference.Id) ||
                        (reference.Id == 0 && names.Contains(CategorySupplierResolver.Normalize(reference.Name))))
                        throw new InvalidOperationException("Inactive " + tableName + " / " + reference.Name);
                }
            }

            var existingById = new Dictionary<int, string>();
            foreach (var existing in existingRows ?? Enumerable.Empty<IdNamePair>())
                existingById[existing.Id] = existing.Name ?? string.Empty;

            var count = 0;
            foreach (var pair in finalById)
            {
                if (existingById.TryGetValue(pair.Key, out var currentName) &&
                    !string.Equals(CategorySupplierResolver.Normalize(currentName), pair.Value, StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                }
            }

            return count;
        }

        private static async Task EnsureDedicatedRowsDoNotTargetRemoteIdentitiesAsync(
            Microsoft.Data.Sqlite.SqliteConnection conn,
            Microsoft.Data.Sqlite.SqliteTransaction tx,
            string tableName,
            string remoteIdColumn,
            IEnumerable<int> ids)
        {
            var validTarget =
                (string.Equals(tableName, "suppliers", StringComparison.Ordinal) &&
                 string.Equals(remoteIdColumn, "remote_supplier_id", StringComparison.Ordinal)) ||
                (string.Equals(tableName, "categories", StringComparison.Ordinal) &&
                 string.Equals(remoteIdColumn, "remote_category_id", StringComparison.Ordinal));
            if (!validTarget)
            {
                throw new ArgumentOutOfRangeException(nameof(tableName));
            }

            var distinctIds = (ids ?? Enumerable.Empty<int>()).Distinct().ToArray();
            if (distinctIds.Length == 0)
            {
                return;
            }

            var conflicts = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(1) FROM " + tableName +
                " WHERE id IN @ids AND " + remoteIdColumn + " IS NOT NULL",
                new { ids = distinctIds },
                tx).ConfigureAwait(false);
            if (conflicts > 0)
            {
                throw new InvalidOperationException(
                    "Dedicated local catalog rows cannot overwrite remote category or supplier identities.");
            }
        }

        private sealed class IdNamePair
        {
            public int Id { get; set; }
            public bool Inactive { get; set; }
            public string Name { get; set; } = string.Empty;
        }

        private sealed class PriceHistoryInsertResult
        {
            public int Duplicates { get; set; }
            public int Inserted { get; set; }
            public int Skipped { get; set; }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Win7POS.Data.Backup;
using Win7POS.Core;
using Win7POS.Core.Audit;
using Win7POS.Core.Import;
using Win7POS.Core.ImportDb;
using Win7POS.Data;
using Win7POS.Data.Adapters;
using Win7POS.Data.Import;
using Win7POS.Data.ImportDb;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Infrastructure;
using Win7POS.Wpf.Localization;

namespace Win7POS.Wpf.Import
{
    public sealed class ImportWorkflowService
    {
        private readonly FileLogger _logger = new FileLogger("ImportWorkflowService");
        private readonly AuditLogRepository _audit = new AuditLogRepository();

        internal Func<SqliteConnectionFactory, string, Task> BackupAsync { get; set; } =
            (factory, path) => new SqliteOnlineBackup(factory).CreateVerifiedAsync(path);

        public Task<ImportAnalyzeUiResult> AnalyzeAsync(string filePath, string dbPath = "", int maxItems = 200,
            ImportApplyOptions options = null, CancellationToken token = default)
        {
            var captured = options?.Copy() ?? new ImportApplyOptions();
            return Task.Run(() => AnalyzeCoreAsync(filePath, dbPath, maxItems, captured, token), token);
        }

        private async Task<ImportAnalyzeUiResult> AnalyzeCoreAsync(string filePath, string dbPath, int maxItems,
            ImportApplyOptions options, CancellationToken token)
        {
            _logger.LogInfo("Analyze start: " + filePath);
            try
            {
                ParsedImportSource source;
                ImportSource content;
                using (ImportSource.Capture(filePath, token, out content))
                    source = await LoadParseResultAsync(filePath, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var rows = ImportAnalyzer.UniqueRows(source.Parse);
                var analysis = ImportAnalyzer.Analyze(source.Parse);
                token.ThrowIfCancellationRequested();
                var opt = ResolveDbOptions(dbPath);
                DbInitializer.EnsureCreated(opt);
                var factory = new SqliteConnectionFactory(opt);
                ImportDiffResult diff;
                using (var conn = factory.Open())
                    diff = await new ImportDiffer(new ProductSnapshotLookupAdapter(conn, null))
                        .DiffAsync(rows, maxItems, options).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var result = new ImportAnalyzeUiResult
                {
                    NewCount = diff.Summary.NewProduct,
                    UpdateCount = diff.Summary.UpdatePrice + diff.Summary.UpdateName + diff.Summary.UpdateBoth,
                    UnchangedCount = diff.Summary.NoChange,
                    ErrorCount = analysis.ErrorRows + diff.Summary.InvalidRow + (source.WorkbookAnalysis?.Errors.Count ?? 0),
                    Summary = BuildAnalyzeSummary(filePath, opt.DbPath, source.Parse, analysis, diff, source.WorkbookAnalysis),
                    RowsModel = rows,
                    Diff = diff, Fields = options, File = content, Database = opt.DbPath,
                    Total = source.Parse.TotalRows, Errors = source.Parse.Errors, DuplicateCount = analysis.Duplicates,
                    DedicatedSuppliers = source.DedicatedSuppliers ?? Array.Empty<Core.ImportDb.SupplierRow>(),
                    DedicatedCategories = source.DedicatedCategories ?? Array.Empty<Core.ImportDb.CategoryRow>(),
                    PriceHistoryRows = source.PriceHistoryRows ?? Array.Empty<Core.ImportDb.PriceHistoryRow>()
                };

                result.Items.AddRange(result.Page(0, maxItems));
                _logger.LogInfo("Analyze end: ok, items=" + result.Items.Count);
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Analyze failed");
                throw;
            }
        }

        public async Task<ImportApplyUiResult> ApplyAsync(
            object rowsModel,
            object diffModel,
            bool insertNew,
            bool updatePrice,
            bool updateName,
            bool dryRun,
            string dbPath = "",
            IReadOnlyList<Core.ImportDb.SupplierRow> dedicatedSuppliers = null,
            IReadOnlyList<Core.ImportDb.CategoryRow> dedicatedCategories = null,
            IReadOnlyList<Core.ImportDb.PriceHistoryRow> priceHistoryRows = null,
            bool updateCost = false, bool updateStock = false, bool updateDetails = false,
            CancellationToken token = default)
        {
            _logger.LogInfo("Apply start");
            try
            {
                var rows = rowsModel as IReadOnlyList<ImportRow>;
                if (rows == null || rows.Count == 0)
                    throw new InvalidOperationException(PosLocalization.T("import.missingAnalyzedRows"));

                var expectedDiff = diffModel as ImportAnalyzeUiResult;
                if (expectedDiff == null)
                    throw new InvalidOperationException(PosLocalization.T("import.analyzeFirst"));

                var options = new ImportApplyOptions
                {
                    InsertNew = insertNew,
                    UpdatePrice = updatePrice,
                    UpdateName = updateName, UpdateCost = updateCost, UpdateStock = updateStock, UpdateDetails = updateDetails,
                    DryRun = dryRun
                };

                var opt = ResolveDbOptions(dbPath);
                if (expectedDiff.Database != opt.DbPath || !ReferenceEquals(expectedDiff.RowsModel, rows) ||
                    !options.SameFields(expectedDiff.Fields) || expectedDiff.ErrorCount != 0)
                    throw new InvalidOperationException(PosLocalization.T("import.previewStale"));

                var factory = new SqliteConnectionFactory(opt);
                string backupSummary = string.Empty;
                var apply = await Task.Run(async () =>
                {
                    using (expectedDiff.File.Verify(token))
                    {
                        if (!options.DryRun)
                        {
                            var backupPath = Path.Combine(AppPaths.BackupsDirectory,
                                "import_preapply_" + Guid.NewGuid().ToString("N") + ".db");
                            try { await BackupAsync(factory, backupPath).ConfigureAwait(false); }
                            catch (Exception ex)
                            {
                                throw new InvalidOperationException(PosLocalization.T("import.backupNotCreated"), ex);
                            }
                            backupSummary = PosLocalization.F("import.backupCreated", backupPath);
                        }
                        var useSheets = options.UpdateDetails || expectedDiff.NewCount > 0;
                        try
                        {
                            return await new ProductImportApplyService(factory).ApplyAsync(rows, options,
                                useSheets ? expectedDiff.DedicatedSuppliers : null,
                                useSheets ? expectedDiff.DedicatedCategories : null,
                                expectedDiff.PriceHistoryRows, expectedDiff.Diff, token).ConfigureAwait(false);
                        }
                        catch (ImportPreviewChangedException ex)
                        {
                            throw new InvalidOperationException(PosLocalization.T("import.previewStale"), ex);
                        }
                    }
                }, token).ConfigureAwait(false);
                var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var details = AuditDetails.Kv(
                    ("csvPath", string.Empty),
                    ("backupPath", backupSummary ?? string.Empty),
                    ("insertNew", options.InsertNew.ToString()),
                    ("updatePrice", options.UpdatePrice.ToString()),
                    ("updateName", options.UpdateName.ToString()),
                    ("dryRun", options.DryRun.ToString()),
                    ("appliedInserted", apply.AppliedInserted.ToString()),
                    ("appliedUpdated", apply.AppliedUpdated.ToString()),
                    ("noChange", apply.NoChange.ToString()),
                    ("errors", apply.ErrorsCount.ToString()));
                if (!dryRun)
                {
                    try { await _audit.AppendAsync(opt, ts, AuditActions.ImportApply, details).ConfigureAwait(false); }
                    catch (Exception ex) { _logger.LogError(ex, "Committed import audit failed"); }
                }

                var summary = BuildApplySummary(opt.DbPath, options, apply);
                if (!string.IsNullOrWhiteSpace(backupSummary))
                    summary = backupSummary + Environment.NewLine + summary;

                var result = new ImportApplyUiResult
                {
                    Success = true, Applied = apply,
                    Summary = summary
                };
                _logger.LogInfo("Apply end: success, changed=" + apply.ChangedBarcodes.Count);
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Apply failed");
                throw;
            }
        }

        /// <summary>Carica CSV o XLSX e restituisce parse + fogli dedicati (per XLSX).</summary>
        private static async Task<ParsedImportSource> LoadParseResultAsync(string filePath, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new InvalidOperationException("Missing file path.");
            if (!File.Exists(filePath))
                throw new FileNotFoundException("File not found.", filePath);

            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext == ".csv")
            {
                var parse = CsvImportParser.ParseLines(File.ReadLines(filePath, new UTF8Encoding(false, true)), token);
                return new ParsedImportSource
                {
                    Parse = parse,
                    DedicatedSuppliers = Array.Empty<Core.ImportDb.SupplierRow>(),
                    DedicatedCategories = Array.Empty<Core.ImportDb.CategoryRow>(),
                    PriceHistoryRows = Array.Empty<Core.ImportDb.PriceHistoryRow>()
                };
            }
            if (ext == ".xlsx" || ext == ".xls")
            {
                var workbook = await Task.Run(() => ProductDbExcelReader.Read(filePath)).ConfigureAwait(false);
                var rows = ConvertProductRowsToImportRows(workbook?.Products ?? Array.Empty<ProductRow>());
                var parse = new CsvParseResult { TotalRows = rows.Count };
                FillParseResultRows(parse, rows);
                return new ParsedImportSource
                {
                    Parse = parse,
                    WorkbookAnalysis = ProductDbAnalysis.Analyze(workbook),
                    DedicatedSuppliers = workbook?.Suppliers?.ToList() ?? new List<Core.ImportDb.SupplierRow>(),
                    DedicatedCategories = workbook?.Categories?.ToList() ?? new List<Core.ImportDb.CategoryRow>(),
                    PriceHistoryRows = workbook?.PriceHistory?.ToList() ?? new List<Core.ImportDb.PriceHistoryRow>()
                };
            }
            throw new NotSupportedException("Formato non supportato. Usa .csv, .xls o .xlsx.");
        }

        private static void FillParseResultRows(CsvParseResult parse, List<ImportRow> rows)
        {
            parse.Rows.Clear();
            foreach (var r in rows) parse.Rows.Add(r);
        }

        private static List<ImportRow> ConvertProductRowsToImportRows(IEnumerable<ProductRow> products)
        {
            var list = new List<ImportRow>();
            foreach (var p in products ?? Enumerable.Empty<ProductRow>())
            {
                if (string.IsNullOrWhiteSpace(p?.Barcode)) continue;
                list.Add(new ImportRow
                {
                    Barcode = p.Barcode,
                    ArticleCode = p.ArticleCode ?? string.Empty,
                    Name = p.Name ?? string.Empty,
                    Name2 = p.Name2 ?? string.Empty,
                    LineNumber = p.LineNumber, HasPrice = p.HasRetailPrice,
                    UnitPrice = p.RetailPrice, PurchaseOld = p.PurchaseOld, RetailOld = p.RetailOld,
                    Cost = p.HasPurchasePrice ? (int?)p.PurchasePrice : null,
                    Stock = p.HasStock ? (decimal?)p.StockQty : null,
                    SupplierId = p.SupplierId, CategoryId = p.CategoryId,
                    SupplierName = p.SupplierName ?? string.Empty,
                    CategoryName = p.CategoryName ?? string.Empty
                });
            }
            return list;
        }

        private static PosDbOptions ResolveDbOptions(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
                return PosDbOptions.ForPath(AppPaths.DbPath);
            return PosDbOptions.ForPath(dbPath);
        }

        private static string DescribeSheetState(bool hasSheet, bool hasFunctionalRows)
        {
            if (!hasSheet) return PosLocalization.T("import.sheetAbsent");
            return PosLocalization.T(hasFunctionalRows ? "import.sheetPresent" : "import.sheetUnusable");
        }

        private static string BuildAnalyzeSummary(
            string filePath,
            string dbPath,
            CsvParseResult parse,
            ImportAnalysis analysis,
            ImportDiffResult diff,
            ProductDbAnalysis workbookAnalysis)
        {
            var s = diff.Summary;
            var fileName = Path.GetFileName(filePath ?? string.Empty);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(PosLocalization.T("import.summaryAnalysisTitle"));
            sb.AppendLine(PosLocalization.F("import.summaryFile", fileName));
            sb.AppendLine(PosLocalization.F(
                "import.summaryRows",
                parse.TotalRows,
                analysis.ValidRows,
                analysis.ErrorRows,
                analysis.Duplicates));
            sb.AppendLine(PosLocalization.F(
                "import.summaryDiff",
                s.NewProduct,
                s.UpdatePrice,
                s.UpdateName,
                s.UpdateBoth,
                s.NoChange,
                s.InvalidRow));

            if (workbookAnalysis != null)
            {
                sb.AppendLine(PosLocalization.F(
                    "import.summaryWorkbook",
                    workbookAnalysis.ProductsCount,
                    workbookAnalysis.SuppliersCount,
                    workbookAnalysis.CategoriesCount,
                    workbookAnalysis.PriceHistoryCount));
                sb.AppendLine(PosLocalization.F(
                    "import.summaryDedicatedSheets",
                    DescribeSheetState(workbookAnalysis.HasSuppliersSheet, workbookAnalysis.HasFunctionalSuppliersSheet),
                    DescribeSheetState(workbookAnalysis.HasCategoriesSheet, workbookAnalysis.HasFunctionalCategoriesSheet)));
                if (workbookAnalysis.Errors.Count > 0 || workbookAnalysis.Warnings.Count > 0)
                {
                    sb.AppendLine(PosLocalization.F(
                        "import.summaryWorkbookIssues",
                        workbookAnalysis.Errors.Count,
                        workbookAnalysis.Warnings.Count));
                }
            }
            else
            {
                var uniqueSuppliers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var uniqueCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in parse.Rows)
                {
                    var sn = CategorySupplierResolver.Normalize(row?.SupplierName);
                    if (sn.Length > 0) uniqueSuppliers.Add(sn);
                    var cn = CategorySupplierResolver.Normalize(row?.CategoryName);
                    if (cn.Length > 0) uniqueCategories.Add(cn);
                }
                sb.AppendLine(PosLocalization.T("import.summaryCsvSource"));
                sb.AppendLine(PosLocalization.F("import.summaryCsvFallback", uniqueSuppliers.Count, uniqueCategories.Count));
            }
            return sb.ToString().TrimEnd();
        }

        private static string BuildApplySummary(string dbPath, ImportApplyOptions options, ImportApplyResult apply)
        {
            var sb = new StringBuilder();
            sb.AppendLine(PosLocalization.T("import.summaryApplyTitle"));
            sb.AppendLine(PosLocalization.F(
                "import.summaryProducts",
                apply.AppliedInserted,
                apply.AppliedUpdated,
                apply.NoChange,
                apply.Skipped,
                apply.ErrorsCount));
            sb.AppendLine(PosLocalization.F(
                "import.summarySuppliers",
                apply.SuppliersFromSheet,
                apply.SuppliersFromDb,
                apply.SuppliersCreated));
            sb.AppendLine(PosLocalization.F(
                "import.summaryCategories",
                apply.CategoriesFromSheet,
                apply.CategoriesFromDb,
                apply.CategoriesCreated));
            sb.AppendLine(PosLocalization.F(
                "import.summaryPriceHistory",
                apply.PriceHistoryInserted,
                apply.PriceHistorySkipped));
            if (apply.SupplierNameOverwrittenCount > 0 || apply.CategoryNameOverwrittenCount > 0)
            {
                sb.AppendLine(PosLocalization.F(
                    "import.summaryOverwrites",
                    apply.SupplierNameOverwrittenCount,
                    apply.CategoryNameOverwrittenCount));
            }
            sb.AppendLine(PosLocalization.F("import.historyDuplicates", apply.PriceHistoryDuplicates));
            sb.AppendLine(PosLocalization.F("import.summaryChangedBarcodes", apply.ChangedBarcodes.Count));
            return sb.ToString().TrimEnd();
        }
    }

    public sealed class ImportAnalyzeUiResult
    {
        public string Summary { get; set; } = string.Empty;
        public int NewCount { get; set; }
        public int UpdateCount { get; set; }
        public int UnchangedCount { get; set; }
        public int ErrorCount { get; set; }
        public List<object> Items { get; } = new List<object>();
        public object RowsModel { get; set; }
        public object DiffModel => this;
        internal ImportDiffResult Diff { get; set; }
        internal ImportSource File { get; set; }
        internal string Database { get; set; }
        internal ImportApplyOptions Fields { get; set; }
        internal IReadOnlyList<ImportParseError> Errors { get; set; }
        public int Total { get; set; }
        public int DuplicateCount { get; set; }
        public int PreviewCount => Errors.Count + ((IReadOnlyList<ImportRow>)RowsModel).Count;

        public IEnumerable<object> Page(int start, int count)
        {
            var rows = (IReadOnlyList<ImportRow>)RowsModel;
            for (int n = start; n < PreviewCount && n - start < count; n++)
            {
                if (n < Errors.Count)
                {
                    var error = Errors[n];
                    yield return new ImportDiffItem { LineNumber = error.LineNumber, Kind = ImportDiffKind.InvalidRow,
                        Details = ImportFeedback.Error(error) };
                    continue;
                }
                int index = n - Errors.Count;
                var row = rows[index];
                var item = index < Diff.Items.Count ? Diff.Items[index] : ImportDiffer.Describe(row, Diff.Baseline, Fields);
                Diff.Baseline.TryGetValue(row.Barcode, out var old);
                item.Details = item.Kind == ImportDiffKind.InvalidRow
                    ? PosLocalization.T("import.invalidRow") : DescribeFields(row, old);
                yield return item;
            }
        }

        private string DescribeFields(ImportRow row, ProductSnapshot old)
        {
            var parts = new List<string>();
            void Field(string label, object before, object value, bool enabled)
            {
                if (value == null || value.ToString() == "" || Equals(before, value)) return;
                var update = old == null ? Fields.InsertNew : enabled;
                parts.Add(ImportFeedback.Label(label) + " " + (before ?? "—") + (update ? " → " : " × ") + value);
            }
            Field("Name", old?.Name, row.Name, Fields.UpdateName);
            Field("Retail", old?.UnitPrice, row.HasPrice ? (long?)row.UnitPrice : null, Fields.UpdatePrice);
            Field("Cost", old?.Cost, row.Cost, Fields.UpdateCost);
            Field("Stock", old?.Stock, row.Stock, Fields.UpdateStock);
            Field("Article", old?.ArticleCode, row.ArticleCode, Fields.UpdateDetails);
            Field("Name2", old?.Name2, row.Name2, Fields.UpdateDetails);
            Field("Supplier", old?.SupplierName, row.SupplierName, Fields.UpdateDetails);
            Field("Category", old?.CategoryName, row.CategoryName, Fields.UpdateDetails);
            if (!string.IsNullOrEmpty(row.BlankFields)) parts.Add("∅ " + string.Join(", ", row.BlankFields.Split(',').Select(x => ImportFeedback.Label(x.Trim()))));
            return string.Join(" · ", parts);
        }
        public IReadOnlyList<Core.ImportDb.SupplierRow> DedicatedSuppliers { get; set; }
        public IReadOnlyList<Core.ImportDb.CategoryRow> DedicatedCategories { get; set; }
        public IReadOnlyList<Core.ImportDb.PriceHistoryRow> PriceHistoryRows { get; set; }
    }

    public sealed class ImportApplyUiResult
    {
        public string Summary { get; set; } = string.Empty;
        public ImportApplyResult Applied { get; set; }
        public bool Success { get; set; }
    }

    internal sealed class ParsedImportSource
    {
        public CsvParseResult Parse { get; set; } = new CsvParseResult();
        public ProductDbAnalysis WorkbookAnalysis { get; set; }
        public IReadOnlyList<Core.ImportDb.SupplierRow> DedicatedSuppliers { get; set; } = Array.Empty<Core.ImportDb.SupplierRow>();
        public IReadOnlyList<Core.ImportDb.CategoryRow> DedicatedCategories { get; set; } = Array.Empty<Core.ImportDb.CategoryRow>();
        public IReadOnlyList<Core.ImportDb.PriceHistoryRow> PriceHistoryRows { get; set; } = Array.Empty<Core.ImportDb.PriceHistoryRow>();
    }

}

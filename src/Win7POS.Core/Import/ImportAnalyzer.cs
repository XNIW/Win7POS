using System.Collections.Generic;

namespace Win7POS.Core.Import
{
    public static class ImportAnalyzer
    {
        public static List<ImportRow> UniqueRows(CsvParseResult source)
        {
            var rows = new Dictionary<string, ImportRow>(System.StringComparer.OrdinalIgnoreCase);
            var unique = new List<ImportRow>();
            foreach (var row in source.Rows)
            {
                if (!rows.TryGetValue(row.Barcode, out var first))
                {
                    rows.Add(row.Barcode, row);
                    unique.Add(row);
                    continue;
                }
                if (first.Barcode != row.Barcode || first.Name != row.Name || first.HasPrice != row.HasPrice ||
                    first.UnitPrice != row.UnitPrice || first.Cost != row.Cost || first.Stock != row.Stock ||
                    first.Name2 != row.Name2 || first.ArticleCode != row.ArticleCode ||
                    first.SupplierName != row.SupplierName || first.SupplierId != row.SupplierId ||
                    first.CategoryName != row.CategoryName || first.CategoryId != row.CategoryId ||
                    first.RetailOld != row.RetailOld || first.PurchaseOld != row.PurchaseOld)
                    source.Errors.Add(new ImportParseError { LineNumber = row.LineNumber, Column = "Barcode",
                        Original = row.Barcode, Message = "ConflictingDuplicate: " + first.LineNumber });
            }
            return unique;
        }

        public static ImportAnalysis Analyze(CsvParseResult parseResult)
        {
            var result = new ImportAnalysis();
            if (parseResult == null) return result;

            result.TotalRows = parseResult.TotalRows;
            result.ErrorRows = parseResult.Errors.Count;
            foreach (var e in parseResult.Errors)
            {
                if (e.Message.StartsWith("MissingBarcode")) result.MissingBarcode += 1;
                if (e.Message.StartsWith("InvalidPrice")) result.InvalidPrice += 1;
            }

            var seen = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            foreach (var row in parseResult.Rows)
            {
                if (seen.Contains(row.Barcode))
                {
                    result.Duplicates += 1;
                    continue;
                }

                seen.Add(row.Barcode);
                result.ValidRows += 1;
            }

            return result;
        }
    }
}

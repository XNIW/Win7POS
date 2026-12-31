using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Win7POS.Core.Models;

namespace Win7POS.Core.Import
{
    public static class CsvImportParser
    {
        private static readonly string[] Short = { "Barcode", "Name", "Retail", "Cost", "Stock" };
        private static readonly string[] Legacy = { "Barcode", "Article", "Name", "Name2", "Retail", "Cost", "PurchaseOld", "RetailOld", "Supplier", "Category", "Stock" };

        public static CsvParseResult Parse(string content)
        {
            using (var reader = new StringReader(content ?? ""))
                return ParseLines(Lines(reader));
        }

        private static IEnumerable<string> Lines(TextReader reader)
        {
            string line;
            while ((line = reader.ReadLine()) != null) yield return line;
        }

        public static CsvParseResult ParseLines(IEnumerable<string> lines, CancellationToken token = default)
        {
            var result = new CsvParseResult();
            var lineNumber = 0;
            char delimiter = '\0';
            string[] schema = null;
            int width = 0;
            foreach (var raw in lines)
            {
                token.ThrowIfCancellationRequested();
                lineNumber++;
                var line = (raw ?? "").TrimStart('\uFEFF');
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (delimiter == '\0') delimiter = FirstSeparator(line);
                result.TotalRows++;
                var cells = Split(line, delimiter);
                void Reject(string reason, string column, string original = "")
                {
                    result.Errors.Add(new ImportParseError { LineNumber = lineNumber, Column = column,
                        Original = original, Message = reason + ": " + column });
                }
                var header = schema == null && cells != null && cells.Length >= 2 &&
                    cells[0].Equals("Barcode", StringComparison.OrdinalIgnoreCase);
                if (cells == null || cells.Length < (header || width == 2 ? 2 : 3) || cells.Length > 11)
                {
                    Reject("InvalidColumns", "CSV");
                    continue;
                }
                if (schema == null)
                {
                    width = cells.Length;
                    if (header)
                    {
                        schema = cells.Select(Header).ToArray();
                        if (schema.Any(string.IsNullOrEmpty) || schema.Distinct().Count() != width)
                        {
                            Reject("InvalidColumns", "Header");
                            break;
                        }
                        result.TotalRows--;
                        continue;
                    }
                    schema = width < 6 ? Short : Legacy;
                }
                if (cells.Length != width)
                {
                    Reject("InvalidColumns", "CSV");
                    continue;
                }
                string Field(string key)
                {
                    var n = Array.IndexOf(schema, key);
                    return n < 0 || n >= width ? "" : cells[n];
                }
                var code = Field("Barcode");
                if (code.Length == 0) { Reject("MissingBarcode", "Barcode"); continue; }
                var row = new ImportRow
                {
                    LineNumber = lineNumber, Barcode = code, Name = Field("Name"), ArticleCode = Field("Article"),
                    Name2 = Field("Name2"), CategoryName = Field("Category"), SupplierName = Field("Supplier"),
                    HasPrice = Field("Retail").Length != 0
                };
                var valid = true;
                for (int n = 0; n < cells.Length; n++)
                {
                    var field = schema[n];
                    var value = cells[n];
                    if (value.Length == 0)
                    {
                        row.BlankFields += (row.BlankFields.Length == 0 ? "" : ", ") + field;
                        continue;
                    }
                    if (field == "Stock")
                    {
                        if (StockQuantityPolicy.TryParse(value.Replace(',', '.'), out var qty)) row.Stock = qty;
                        else { Reject("InvalidStock", field, value); valid = false; break; }
                    }
                    if (field == "Retail" || field == "Cost" || field == "PurchaseOld" || field == "RetailOld")
                    {
                        if (!CatalogPrice.TryWhole(value, field == "Cost" || field == "PurchaseOld", out var amount))
                        {
                            Reject("InvalidPrice", field, value); valid = false; break;
                        }
                        if (field == "Retail") row.UnitPrice = amount;
                        if (field == "Cost") row.Cost = (int)amount;
                        if (field == "PurchaseOld") row.PurchaseOld = (int)amount;
                        if (field == "RetailOld") row.RetailOld = amount;
                    }
                }
                if (valid) result.Rows.Add(row);
            }
            return result;
        }

        private static string Header(string value)
        {
            switch (value.ToLowerInvariant().Replace(" ", "").Replace(".", "").Replace("_", ""))
            {
                case "barcode": return "Barcode";
                case "nome": case "name": return "Name";
                case "codarticolo": case "articlecode": return "Article";
                case "secondonome": case "name2": return "Name2";
                case "vendita": case "price": case "retailprice": case "unitprice": case "retail": return "Retail";
                case "acquisto": case "purchaseprice": case "cost": return "Cost";
                case "purchaseold": return "PurchaseOld";
                case "retailold": return "RetailOld";
                case "stock": case "stockqty": return "Stock";
                case "fornitore": case "supplier": case "suppliername": return "Supplier";
                case "categoria": case "category": case "categoryname": return "Category";
                default: return "";
            }
        }

        private static char FirstSeparator(string line)
        {
            var quoted = false;
            foreach (var ch in line)
            {
                if (ch == '"') quoted = !quoted;
                if (!quoted && (ch == ';' || ch == ',')) return ch;
            }
            return ';';
        }

        private static string[] Split(string line, char delimiter)
        {
            var cells = new List<string>();
            var value = new StringBuilder();
            bool quoted = false, closed = false;
            for (int i = 0; i < line.Length; i++)
            {
                var ch = line[i];
                if (quoted)
                {
                    if (ch != '"') value.Append(ch);
                    else if (i + 1 < line.Length && line[i + 1] == '"') { value.Append('"'); i++; }
                    else { quoted = false; closed = true; }
                }
                else if (ch == delimiter)
                {
                    cells.Add(value.ToString().Trim());
                    if (cells.Count > 11) return null;
                    value.Clear(); closed = false;
                }
                else if (closed) { if (!char.IsWhiteSpace(ch)) return null; }
                else if (ch == '"') { if (value.Length != 0) return null; quoted = true; }
                else value.Append(ch);
            }
            if (quoted) return null;
            cells.Add(value.ToString().Trim());
            return cells.ToArray();
        }
    }
}

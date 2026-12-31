using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;
using ExcelDataReader;
using Win7POS.Core.Import;
using Win7POS.Core.ImportDb;

namespace Win7POS.Data.ImportDb
{
    public static class ProductDbExcelReader
    {
        private const string SheetProducts = "Products";
        private const string SheetProductos = "Productos";
        private const string SheetSuppliers = "Suppliers";
        private const string SheetProveedores = "Proveedores";
        private const string SheetCategories = "Categories";
        private const string SheetCategorias = "Categorías";
        private const string SheetPriceHistory = "PriceHistory";

        /// <summary>Legge file Excel .xlsx (usa ClosedXML).</summary>
        public static ProductDbWorkbook Read(string xlsxPath)
        {
            if (string.IsNullOrWhiteSpace(xlsxPath) || !File.Exists(xlsxPath))
                throw new FileNotFoundException("Excel file not found.", xlsxPath);

            var ext = Path.GetExtension(xlsxPath).ToLowerInvariant();
            if (ext == ".xls")
                return ReadWithExcelDataReader(xlsxPath);

            using (var workbook = new XLWorkbook(xlsxPath))
            {
                var result = new ProductDbWorkbook
                {
                    HasSuppliersSheet = FindWorksheet(workbook, null, SheetSuppliers, SheetProveedores) != null,
                    HasCategoriesSheet = FindWorksheet(workbook, null, SheetCategories, SheetCategorias) != null,
                    HasPriceHistorySheet = FindWorksheet(workbook, null, SheetPriceHistory) != null,
                    Products = ReadProducts(workbook),
                    Suppliers = ReadSuppliers(workbook),
                    Categories = ReadCategories(workbook),
                    PriceHistory = ReadPriceHistory(workbook)
                };
                return result;
            }
        }

        /// <summary>Legge file Excel .xls e .xlsx con ExcelDataReader (supporta Excel 97-2003).</summary>
        public static ProductDbWorkbook ReadWithExcelDataReader(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException("Excel file not found.", path);

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

            using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = ExcelReaderFactory.CreateReader(stream))
            {
                // DataTable makes duplicate headers unique. Capture the original cells
                // before that step, then validate only the sheet selected as Products.
                var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                var conf = new ExcelDataSetConfiguration
                {
                    ConfigureDataTable = _ => new ExcelDataTableConfiguration
                    {
                        UseHeaderRow = true,
                        ReadHeaderRow = row => headers[row.Name] = Enumerable.Range(0, row.FieldCount)
                            .Select(col => ToString(row.GetValue(col))).ToArray()
                    }
                };
                var dataSet = reader.AsDataSet(conf);
                var suppliersSheet = GetSheet(dataSet, SheetSuppliers, SheetProveedores, null);
                var categoriesSheet = GetSheet(dataSet, SheetCategories, SheetCategorias, null);
                var historySheet = GetSheet(dataSet, SheetPriceHistory, null, null);

                var productSheet = GetSheet(dataSet, SheetProducts, SheetProductos, 0);
                if (productSheet != null && headers.TryGetValue(productSheet.TableName, out var raw))
                    ValidateProductHeaders(productSheet.TableName, raw);
                var products = ReadProductsFromDataTable(productSheet);
                var suppliers = ReadSuppliersFromDataTable(suppliersSheet);
                var categories = ReadCategoriesFromDataTable(categoriesSheet);
                var history = ReadPriceHistoryFromDataTable(historySheet);

                return new ProductDbWorkbook
                {
                    HasSuppliersSheet = suppliersSheet != null,
                    HasCategoriesSheet = categoriesSheet != null,
                    HasPriceHistorySheet = historySheet != null,
                    Products = products,
                    Suppliers = suppliers,
                    Categories = categories,
                    PriceHistory = history
                };
            }
        }

        private static IXLWorksheet FindWorksheet(XLWorkbook workbook, int? fallbackIndex, params string[] names)
        {
            if (workbook == null) return null;

            foreach (var name in names ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var sheet = workbook.Worksheets.FirstOrDefault(ws =>
                    string.Equals(ws.Name, name, StringComparison.OrdinalIgnoreCase));
                if (sheet != null) return sheet;
            }

            if (fallbackIndex.HasValue && fallbackIndex.Value >= 1 && workbook.Worksheets.Count >= fallbackIndex.Value)
                return workbook.Worksheet(fallbackIndex.Value);

            return null;
        }

        private static DataTable GetSheet(DataSet ds, string name1, string name2, int? fallbackIndex)
        {
            if (ds.Tables.Contains(name1)) return ds.Tables[name1];
            if (!string.IsNullOrEmpty(name2) && ds.Tables.Contains(name2)) return ds.Tables[name2];
            if (fallbackIndex.HasValue && ds.Tables.Count > fallbackIndex.Value)
                return ds.Tables[fallbackIndex.Value];
            return null;
        }

        private static IReadOnlyList<ProductRow> ReadProductsFromDataTable(DataTable dt)
        {
            if (dt == null || dt.Rows.Count == 0) return Array.Empty<ProductRow>();
            var rows = new List<ProductRow>();
            var barcodeCol = FindColumn(dt, "Código de barras", "Barcode", "A");
            var canonical = FindColumn(dt, "Barcode", "Código de barras") >= 0;
            var map = ProductColumns((names, fallback) =>
            {
                var column = FindColumn(dt, names);
                return column >= 0 || canonical ? column : fallback;
            });

            for (var r = 0; r < dt.Rows.Count; r++)
            {
                var row = dt.Rows[r];
                var barcode = NormalizeBarcode(GetCell(row, barcodeCol));
                if (string.IsNullOrEmpty(barcode)) continue;

                rows.Add(ReadProduct(barcode, r + 2, key => GetCell(row, map[key])));
            }
            return rows;
        }

        private static int FindColumn(DataTable dt, params string[] names)
        {
            if (dt == null) return -1;
            foreach (var n in names ?? Array.Empty<string>())
            {
                if (string.IsNullOrEmpty(n)) continue;
                if (dt.Columns.Contains(n)) return dt.Columns.IndexOf(n);
                var col = dt.Columns.Cast<DataColumn>().FirstOrDefault(c =>
                    string.Equals(c.ColumnName, n, StringComparison.OrdinalIgnoreCase));
                if (col != null) return col.Ordinal;
            }
            if (names != null && names.Length > 0 && names[names.Length - 1].Length == 1)
            {
                var c = names[names.Length - 1][0];
                if (c >= 'A' && c <= 'Z') return c - 'A';
            }
            return -1;
        }

        private static object GetCell(DataRow row, int col)
        {
            if (col < 0 || row == null || col >= row.Table.Columns.Count) return null;
            return row[col];
        }

        private static string NormalizeName(string s)
        {
            if (s == null) return string.Empty;
            var t = s.Trim();
            if (t.Length == 0) return string.Empty;
            return string.Join(" ", t.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
        }

        private static IReadOnlyList<SupplierRow> ReadSuppliersFromDataTable(DataTable dt)
        {
            if (dt == null || dt.Rows.Count == 0) return Array.Empty<SupplierRow>();
            var rows = new List<SupplierRow>();
            var idCol = FindColumn(dt, "id", "Id", "A");
            var nameCol = FindColumn(dt, "name", "Name", "B");
            for (var r = 0; r < dt.Rows.Count; r++)
            {
                var row = dt.Rows[r];
                var name = NormalizeName(ToString(GetCell(row, nameCol)));
                if (string.IsNullOrWhiteSpace(name)) continue;
                rows.Add(new SupplierRow { Id = NormalizeInt(GetCell(row, idCol)), Name = name });
            }
            return rows;
        }

        private static IReadOnlyList<CategoryRow> ReadCategoriesFromDataTable(DataTable dt)
        {
            if (dt == null || dt.Rows.Count == 0) return Array.Empty<CategoryRow>();
            var rows = new List<CategoryRow>();
            var idCol = FindColumn(dt, "id", "Id", "A");
            var nameCol = FindColumn(dt, "name", "Name", "B");
            for (var r = 0; r < dt.Rows.Count; r++)
            {
                var row = dt.Rows[r];
                var name = NormalizeName(ToString(GetCell(row, nameCol)));
                if (string.IsNullOrWhiteSpace(name)) continue;
                rows.Add(new CategoryRow { Id = NormalizeInt(GetCell(row, idCol)), Name = name });
            }
            return rows;
        }

        private static IReadOnlyList<PriceHistoryRow> ReadPriceHistoryFromDataTable(DataTable dt)
        {
            if (dt == null || dt.Rows.Count == 0) return Array.Empty<PriceHistoryRow>();
            var rows = new List<PriceHistoryRow>();
            var barcodeCol = FindColumn(dt, "productBarcode", "barcode", "A");
            var tsCol = FindColumn(dt, "timestamp", "B");
            var typeCol = FindColumn(dt, "type", "C");
            var newPriceCol = FindColumn(dt, "newPrice", "E");
            for (var r = 0; r < dt.Rows.Count; r++)
            {
                var row = dt.Rows[r];
                var barcode = NormalizeBarcode(GetCell(row, barcodeCol));
                if (string.IsNullOrEmpty(barcode)) continue;
                var type = ToString(GetCell(row, typeCol));
                if (string.IsNullOrEmpty(type)) type = "retail";
                rows.Add(new PriceHistoryRow
                {
                    ProductBarcode = barcode,
                    Timestamp = NormalizeTimestamp(GetCell(row, tsCol)),
                    Type = type.ToLowerInvariant(),
                    OldPrice = NormalizeNullableMoneyClp64(GetCell(row, FindColumn(dt, "oldPrice", "D"))),
                    NewPrice = RequiredPrice(GetCell(row, newPriceCol)),
                    Source = ToString(GetCell(row, FindColumn(dt, "source", "F"))) ?? string.Empty
                });
            }
            return rows;
        }

        private static void ValidateProductHeaders(string sheet, IReadOnlyList<string> headers)
        {
            var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Barcode"] = "Barcode", ["Código de barras"] = "Barcode"
            };
            ProductColumns((names, fallback) =>
            {
                foreach (var name in names) aliases[name] = names[0];
                return fallback;
            });

            var seen = new Dictionary<string, int>();
            for (var index = 0; index < headers.Count; index++)
            {
                if (!aliases.TryGetValue((headers[index] ?? "").Trim(), out var field)) continue;
                if (seen.TryGetValue(field, out var first))
                    throw new FormatException($"{sheet} · {XLHelper.GetColumnLetterFromNumber(first + 1)} ({headers[first]}) / " +
                        $"{XLHelper.GetColumnLetterFromNumber(index + 1)} ({headers[index]}) → {field}");
                seen.Add(field, index);
            }
        }

        private static int[] ProductColumns(Func<string[], int, int> locate) => new[]
        {
            locate(new[] { "ArticleCode", "Código del artículo", "Codice articolo", "货号" }, 1),
            locate(new[] { "Name", "Nombre del producto" }, 2),
            locate(new[] { "Name2", "Segundo nombre", "Segundo nombre del producto", "Nome 2", "Secondo nome" }, 3),
            locate(new[] { "PurchasePrice", "Precio de compra" }, 4),
            locate(new[] { "RetailPrice", "Precio de venta", "Precio venta" }, 5),
            locate(new[] { "PurchaseOld", "Compra (Antiguo)" }, 6),
            locate(new[] { "RetailOld", "Venta (Antiguo)" }, 7),
            locate(new[] { "SupplierName", "Proveedor", "Supplier" }, 8),
            locate(new[] { "CategoryName", "Categoría", "Category" }, 9),
            locate(new[] { "StockQty", "Existencias", "Stock" }, 10),
            locate(new[] { "SupplierId" }, -1), locate(new[] { "CategoryId" }, -1)
        };

        private static bool Blank(object value) => value == null || value == DBNull.Value ||
            value is string text && string.IsNullOrWhiteSpace(text);

        private static ProductRow ReadProduct(string barcode, int line, Func<int, object> get)
        {
            var purchase = get(3);
            var retail = get(4);
            var stock = get(9);
            T Read<T>(string column, object value, Func<object, T> parse)
            {
                try { return parse(value); }
                catch (Exception ex) when (ex is FormatException || ex is OverflowException)
                {
                    throw new FormatException("Products · " + line + " · " + column + " · " + ToString(value), ex);
                }
            }
            return new ProductRow
            {
                Barcode = barcode, LineNumber = line, ArticleCode = ToString(get(0)), Name = ToString(get(1)), Name2 = ToString(get(2)),
                HasPurchasePrice = !Blank(purchase), PurchasePrice = Read("PurchasePrice", purchase, NormalizeMoneyClp),
                HasRetailPrice = !Blank(retail), RetailPrice = Read("RetailPrice", retail, NormalizeMoneyClp64),
                PurchaseOld = Read("PurchaseOld", get(5), NormalizeMoneyClp),
                RetailOld = Read("RetailOld", get(6), NormalizeMoneyClp64),
                SupplierName = NormalizeName(ToString(get(7))), CategoryName = NormalizeName(ToString(get(8))),
                HasStock = !Blank(stock), StockQty = Read("Stock", stock, NormalizeStock),
                SupplierId = Read("SupplierId", get(10), OptionalId), CategoryId = Read("CategoryId", get(11), OptionalId)
            };
        }

        private static int? OptionalId(object cell)
        {
            if (Blank(cell)) return null;
            if (!int.TryParse(ToString(cell), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                throw new FormatException("Invalid reference ID.");
            return id;
        }

        private static object CellValue(IXLCell cell)
        {
            if (cell.DataType == XLDataType.Number) return cell.GetDouble();
            if (cell.DataType == XLDataType.DateTime) return cell.GetDateTime();
            return CellText(cell);
        }

        private static string CellText(IXLCell cell)
        {
            if (cell == null) return string.Empty;
            var s = cell.GetFormattedString();
            return (s ?? string.Empty).Trim();
        }

        private static IReadOnlyList<ProductRow> ReadProducts(XLWorkbook workbook)
        {
            var ws = FindWorksheet(workbook, 1, SheetProducts, SheetProductos);
            if (ws == null) return Array.Empty<ProductRow>();
            var rows = new List<ProductRow>();
            ValidateProductHeaders(ws.Name, Enumerable.Range(1, ws.Row(1).LastCellUsed()?.Address.ColumnNumber ?? 0)
                .Select(col => CellText(ws.Cell(1, col))).ToArray());
            var headerMap = GetHeaderMap(ws, 1);
            var canonical = headerMap.ContainsKey("Barcode") || headerMap.ContainsKey("Código de barras");
            var map = ProductColumns((names, fallback) =>
            {
                foreach (var name in names) if (headerMap.TryGetValue(name, out var col)) return col;
                return canonical ? -1 : fallback;
            });
            var lastRow = ws.LastRowUsed()?.RowNumber() ?? 1;

            for (var r = 2; r <= lastRow; r++)
            {
                var barcode = NormalizeBarcode(GetCellValueWithFallback(ws, r, headerMap, "A", 0, "Código de barras", "Barcode"));
                if (string.IsNullOrEmpty(barcode)) continue;

                rows.Add(ReadProduct(barcode, r, key => map[key] < 0 ? null : CellValue(ws.Cell(r, map[key] + 1))));
            }
            return rows;
        }

        private static IReadOnlyList<SupplierRow> ReadSuppliers(XLWorkbook workbook)
        {
            var ws = FindWorksheet(workbook, null, SheetSuppliers, SheetProveedores);
            if (ws == null) return Array.Empty<SupplierRow>();

            var rows = new List<SupplierRow>();
            var headerMap = GetHeaderMap(ws, 1);
            var lastRow = ws.LastRowUsed()?.RowNumber() ?? 1;

            for (var r = 2; r <= lastRow; r++)
            {
                var id = NormalizeInt(GetCellValue(ws, r, headerMap, "id", "A", 0));
                var name = NormalizeName(ToString(GetCellValue(ws, r, headerMap, "name", "B", 1)));
                if (string.IsNullOrWhiteSpace(name)) continue;
                rows.Add(new SupplierRow { Id = id, Name = name ?? string.Empty });
            }
            return rows;
        }

        private static IReadOnlyList<CategoryRow> ReadCategories(XLWorkbook workbook)
        {
            var ws = FindWorksheet(workbook, null, SheetCategories, SheetCategorias);
            if (ws == null) return Array.Empty<CategoryRow>();

            var rows = new List<CategoryRow>();
            var headerMap = GetHeaderMap(ws, 1);
            var lastRow = ws.LastRowUsed()?.RowNumber() ?? 1;

            for (var r = 2; r <= lastRow; r++)
            {
                var id = NormalizeInt(GetCellValue(ws, r, headerMap, "id", "A", 0));
                var name = NormalizeName(ToString(GetCellValue(ws, r, headerMap, "name", "B", 1)));
                if (string.IsNullOrWhiteSpace(name)) continue;
                rows.Add(new CategoryRow { Id = id, Name = name ?? string.Empty });
            }
            return rows;
        }

        private static IReadOnlyList<PriceHistoryRow> ReadPriceHistory(XLWorkbook workbook)
        {
            var ws = FindWorksheet(workbook, null, SheetPriceHistory);
            if (ws == null) return Array.Empty<PriceHistoryRow>();

            var rows = new List<PriceHistoryRow>();
            var headerMap = GetHeaderMap(ws, 1);
            var lastRow = ws.LastRowUsed()?.RowNumber() ?? 1;

            for (var r = 2; r <= lastRow; r++)
            {
                var barcode = NormalizeBarcode(GetCellValue(ws, r, headerMap, "productBarcode", "A", 0));
                if (string.IsNullOrEmpty(barcode)) continue;

                var type = ToString(GetCellValue(ws, r, headerMap, "type", "C", 2));
                if (string.IsNullOrEmpty(type)) type = "retail";

                rows.Add(new PriceHistoryRow
                {
                    ProductBarcode = barcode,
                    Timestamp = NormalizeTimestamp(GetCellValue(ws, r, headerMap, "timestamp", "B", 1)),
                    Type = type.ToLowerInvariant(),
                    OldPrice = NormalizeNullableMoneyClp64(GetCellValue(ws, r, headerMap, "oldPrice", "D", 3)),
                    NewPrice = RequiredPrice(GetCellValue(ws, r, headerMap, "newPrice", "E", 4)),
                    Source = ToString(GetCellValue(ws, r, headerMap, "source", "F", 5)) ?? string.Empty
                });
            }
            return rows;
        }

        private static object GetCellValue(IXLWorksheet ws, int row, IReadOnlyDictionary<string, int> headerMap, string headerName, string fallbackCol, int fallbackColIdx)
        {
            IXLCell cell;
            if (headerMap.TryGetValue(headerName, out var col))
                cell = ws.Cell(row, col + 1);
            else
                cell = ws.Cell(row, fallbackColIdx + 1);
            return CellValue(cell);
        }

        /// <summary>Legge il valore della cella provando in ordine più nomi di intestazione, poi fallback colonna.</summary>
        private static object GetCellValueWithFallback(IXLWorksheet ws, int row, IReadOnlyDictionary<string, int> headerMap, string fallbackCol, int fallbackColIdx, params string[] headerNames)
        {
            foreach (var name in headerNames ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (headerMap.TryGetValue(name, out var col))
                    return CellText(ws.Cell(row, col + 1));
            }
            return CellText(ws.Cell(row, fallbackColIdx + 1));
        }

        private static IReadOnlyDictionary<string, int> GetHeaderMap(IXLWorksheet ws, int headerRow)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 10;
            for (var c = 1; c <= lastCol; c++)
            {
                var cell = ws.Cell(headerRow, c);
                var h = CellText(cell);
                if (!string.IsNullOrWhiteSpace(h))
                    map[h] = c - 1;
            }
            return map;
        }

        public static string NormalizeBarcode(object cell)
        {
            if (cell == null) return string.Empty;
            if (cell is string s) return s.Trim();

            if (cell is double d) return ((long)d).ToString(CultureInfo.InvariantCulture);
            if (cell is int i) return i.ToString(CultureInfo.InvariantCulture);
            if (cell is long l) return l.ToString(CultureInfo.InvariantCulture);

            return cell.ToString()?.Trim() ?? string.Empty;
        }

        public static int NormalizeMoneyClp(object cell) => checked((int)NormalizeMoneyClp64(cell));

        private static decimal NormalizeStock(object cell)
        {
            if (cell == null || cell == DBNull.Value || string.IsNullOrWhiteSpace(Convert.ToString(cell, CultureInfo.InvariantCulture))) return 0;
            decimal value;
            if (!Win7POS.Core.Models.StockQuantityPolicy.TryParse(Convert.ToString(cell, CultureInfo.InvariantCulture).Replace(',', '.'), out value))
                throw new FormatException("Invalid stock quantity.");
            return value;
        }

        private static int NormalizeInt(object cell) => OptionalId(cell) ?? throw new FormatException("Missing reference ID.");

        private static long NormalizeMoneyClp64(object cell)
        {
            if (Blank(cell)) return 0;
            if (cell is double d)
            {
                if (double.IsNaN(d) || double.IsInfinity(d) || d < 0) throw new FormatException("Invalid price.");
                return checked((long)Math.Round(d, MidpointRounding.AwayFromZero));
            }
            if (!CatalogPrice.TryWhole(ToString(cell), false, out var value)) throw new FormatException("Invalid CLP price.");
            return value;
        }

        private static long RequiredPrice(object value) => Blank(value)
            ? throw new FormatException("PriceHistory · NewPrice") : NormalizeMoneyClp64(value);

        private static long? NormalizeNullableMoneyClp64(object cell)
        {
            if (cell == null || cell == DBNull.Value || string.IsNullOrWhiteSpace(cell.ToString())) return null;
            return NormalizeMoneyClp64(cell);
        }

        private static string NormalizeTimestamp(object cell)
        {
            if (cell == null) return string.Empty;
            if (cell is DateTime dt) return dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var s = cell.ToString()?.Trim() ?? string.Empty;
            if (s.Length >= 10 && s.Length <= 35) return s;
            return string.Empty;
        }

        private static string ToString(object cell)
        {
            if (cell == null) return string.Empty;
            if (cell is string s) return s.Trim();
            if (cell is double d) return d.ToString(CultureInfo.InvariantCulture);
            return cell.ToString()?.Trim() ?? string.Empty;
        }
    }
}

using System;
using System.Globalization;
using System.Windows.Data;
using Win7POS.Core.Import;
using Win7POS.Wpf.Localization;

namespace Win7POS.Wpf.Import
{
    public sealed class ImportFeedback : IValueConverter
    {
        internal static string Label(string field)
        {
            switch (field)
            {
                case "Name": return PosLocalization.T("supplierExcelImport.fieldProductName");
                case "Name2": return PosLocalization.T("supplierExcelImport.fieldSecondProductName");
                case "Cost": return PosLocalization.T("supplierExcelImport.fieldPurchasePrice");
                case "Retail": return PosLocalization.T("supplierExcelImport.fieldRetailPrice");
                case "Article": return PosLocalization.T("supplierExcelImport.fieldItemNumber");
                case "Supplier": return PosLocalization.T("supplierExcelImport.fieldSupplier");
                case "Category": return PosLocalization.T("supplierExcelImport.fieldCategory");
                case "Stock": return PosLocalization.T("supplierExcelImport.fieldQuantity");
                default: return field;
            }
        }

        // A suggestion is display-only. The original, invalid cell still blocks apply.
        internal static string Correct(string raw)
        {
            var digits = (raw ?? "").Trim().Replace(",", "").Replace(".", "").Replace(" ", "");
            return digits != raw && CatalogPrice.TryWhole(digits, false, out var amount)
                ? PosLocalization.F("import.suggest", amount.ToString(CultureInfo.InvariantCulture))
                : PosLocalization.T("import.correct");
        }

        internal static string Error(ImportParseError error)
        {
            var reason = error.Message.Split(':')[0];
            string text;
            switch (reason)
            {
                case "ConflictingDuplicate": text = PosLocalization.F("import.duplicate", error.Message.Split(':')[1].Trim()); break;
                case "InvalidStock": text = PosLocalization.T("products.invalidStockQuantity"); break;
                case "InvalidPrice": text = Correct(error.Original); break;
                case "MissingBarcode": text = PosLocalization.T("import.invalidRow"); break;
                default: text = PosLocalization.T("import.schema"); break;
            }
            return Label(error.Column) + " · " + error.Original + " · " + text;
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is ImportDiffKind kind)
            {
                switch (kind)
                {
                    case ImportDiffKind.NewProduct: return PosLocalization.T("import.new");
                    case ImportDiffKind.NoChange: return PosLocalization.T("import.unchanged");
                    case ImportDiffKind.InvalidRow: return PosLocalization.T("import.invalid");
                    default: return PosLocalization.T("import.updated");
                }
            }

            var text = value as string;
            if (string.IsNullOrWhiteSpace(text)) return "";
            return SupplierImportAnalyzer.TryParsePrice(text, (string)parameter == "Cost", out var amount)
                ? amount.ToString(CultureInfo.InvariantCulture) + " CLP" : Correct(text);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}

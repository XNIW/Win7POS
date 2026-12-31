using System.Globalization;
using System.Text.RegularExpressions;

namespace Win7POS.Core.Import
{
    // Integer CLP fields accept whole pesos or consistently grouped thousands.
    // Quantities and supplier decimal rounding have separate contracts.
    public static class CatalogPrice
    {
        private static readonly Regex Grouped = new Regex(@"^[1-9][0-9]{0,2}([.,  ])[0-9]{3}(?:\1[0-9]{3})*$", RegexOptions.CultureInvariant);

        public static bool TryWhole(string text, bool purchase, out long price)
        {
            price = 0;
            var raw = text?.Trim() ?? "";
            if (raw.Length == 0 || raw.Length > 25) return false;
            if (Grouped.IsMatch(raw))
                raw = raw.Replace(".", "").Replace(",", "").Replace(" ", "").Replace(" ", "");
            foreach (var ch in raw) if (ch < '0' || ch > '9') return false;
            return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out price)
                && (!purchase || price <= int.MaxValue);
        }
    }
}

using System;
using System.Globalization;

namespace Win7POS.Core.Reports
{
    /// <summary>Pure typed serializer. It neither opens files nor resolves authorization or report data.</summary>
    public static class SalesReportCsvSerializer
    {
        public const string SchemaVersion = "win7pos-sales-report-v1";
        public const string Header = "record_type;schema_version;report_token;coverage;ownership_policy;native_time_policy;origin;internal_id;business_datetime;movement_kind;signed_amount_clp;cash_tendered_clp;change_clp;cash_clp;card_clp;original_cashier_id;reference;provider;external_namespace;external_id;batch_id;source_sheet;source_row;native_positive_sales_clp;native_positive_receipts;native_average_receipt_clp";
        public const string OperatorHeader = "record_type;schema_version;coverage;business_datetime;movement_kind;signed_amount_clp;cash_tendered_clp;change_clp;cash_clp;card_clp;original_cashier_id;reference;receipted_sales_clp;receipt_count;average_receipt_clp";

        public static string SerializeForOperator(SalesReportCsvRow row, SalesReportOrigins availableOrigins)
        {
            if (row == null) throw new ArgumentNullException(nameof(row));
            var fields = new string[15];
            fields[0] = row.IsMetadata ? "REPORT" : "MOVEMENT";
            fields[1] = Text("win7pos-sales-summary-v1");
            fields[2] = Text(row.Coverage.Status.ToString());
            if (!row.IsMetadata)
                WriteMovementFields(fields, 3, row.Entry);
            else if ((availableOrigins & SalesReportOrigins.Native) != 0)
                WriteReceiptFields(fields, 12, row.Summary);
            return string.Join(";", fields);
        }

        public static string Serialize(SalesReportCsvRow row)
        {
            if (row == null) throw new ArgumentNullException(nameof(row));
            var fields = new string[26];
            for (var i = 0; i < fields.Length; i++) fields[i] = string.Empty;
            fields[0] = row.IsMetadata ? "REPORT" : "MOVEMENT";
            fields[1] = Text(SchemaVersion); fields[2] = Text(row.Token.Fingerprint); fields[3] = Text(row.Coverage.Status.ToString());
            fields[4] = Text(row.Token.OwnershipPolicyHash); fields[5] = Text(row.Token.NativeTimePolicyHash);
            if (row.IsMetadata)
            {
                WriteReceiptFields(fields, 23, row.Summary);
            }
            else
            {
                var entry = row.Entry;
                fields[6] = Text(entry.Key.Origin.ToString()); fields[7] = Integer(entry.Key.InternalId);
                WriteMovementFields(fields, 8, entry);
                fields[17] = Text(entry.Provider); fields[18] = Text(entry.ExternalNamespace);
                fields[19] = Text(entry.ExternalId); fields[20] = Text(entry.BatchId); fields[21] = Text(entry.SourceSheet);
                fields[22] = entry.SourceRow.HasValue ? Integer(entry.SourceRow.Value) : string.Empty;
            }
            return string.Join(";", fields);
        }

        private static void WriteMovementFields(string[] fields, int start, SalesReportEntry entry)
        {
            fields[start] = Text(entry.BusinessDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
            fields[start + 1] = Text(entry.MovementKind.ToString());
            fields[start + 2] = Integer(entry.SignedAmountClp);
            fields[start + 3] = Integer(entry.CashTenderedClp);
            fields[start + 4] = Integer(entry.ChangeClp);
            fields[start + 5] = Integer(entry.CashClp);
            fields[start + 6] = Integer(entry.CardClp);
            fields[start + 7] = entry.OriginalCashierId.HasValue ? Integer(entry.OriginalCashierId.Value) : string.Empty;
            fields[start + 8] = Text(entry.Reference);
        }

        private static void WriteReceiptFields(string[] fields, int start, SalesReportSummary summary)
        {
            fields[start] = Integer(summary.NativePositiveSalesClp);
            fields[start + 1] = Integer(summary.NativePositiveReceiptCount);
            fields[start + 2] = summary.NativeAverageReceiptClp.HasValue ? Integer(summary.NativeAverageReceiptClp.Value) : string.Empty;
        }

        public static string Text(string value)
        {
            var text = value ?? string.Empty;
            var first = 0;
            while (first < text.Length && (char.IsWhiteSpace(text[first]) || char.IsControl(text[first]) || char.GetUnicodeCategory(text[first]) == UnicodeCategory.Format)) first++;
            if (first < text.Length && (text[first] == '=' || text[first] == '+' || text[first] == '-' || text[first] == '@')) text = "'" + text;
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }
        private static string Integer(long value) { return value.ToString(CultureInfo.InvariantCulture); }
    }
}

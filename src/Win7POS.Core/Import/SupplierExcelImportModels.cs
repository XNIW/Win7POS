using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Win7POS.Core.Import
{
    public static class AndroidImportKeys
    {
        public const string Barcode = "barcode";
        public const string ProductName = "productName";
        public const string ItemNumber = "itemNumber";
        public const string PurchasePrice = "purchasePrice";
        public const string RetailPrice = "retailPrice";
        public const string Quantity = "quantity";
        public const string Supplier = "supplier";
        public const string Category = "category";
        public const string SecondProductName = "secondProductName";
        public const string TotalPrice = "totalPrice";
        public const string RowNumber = "rowNumber";
        public const string Discount = "discount";
        public const string DiscountedPrice = "discountedPrice";
        public const string OldPurchasePrice = "oldPurchasePrice";
        public const string OldRetailPrice = "oldRetailPrice";
        public const string RealQuantity = "realQuantity";
        public const string Complete = "complete";

        public static readonly string[] RequiredKeys =
        {
            Barcode,
            ProductName,
            PurchasePrice
        };

        public static readonly string[] AllKeys =
        {
            Barcode,
            ProductName,
            ItemNumber,
            PurchasePrice,
            RetailPrice,
            Quantity,
            Supplier,
            Category,
            SecondProductName,
            TotalPrice,
            RowNumber,
            Discount,
            DiscountedPrice,
            OldPurchasePrice,
            OldRetailPrice,
            RealQuantity,
            Complete
        };
    }

    public sealed class SupplierExcelRawTable
    {
        public string SheetName { get; set; } = string.Empty;
        public bool HasHeader { get; set; }
        public int DataRowIndex { get; set; }
        public int DroppedSummaryRows { get; set; }
        public SupplierImportDetectionTrace DetectionTrace { get; set; } = new SupplierImportDetectionTrace();
        public List<SupplierExcelColumn> Columns { get; } = new List<SupplierExcelColumn>();
        public List<SupplierExcelRow> Rows { get; } = new List<SupplierExcelRow>();
    }

    public sealed class SupplierImportColumnCandidateTrace
    {
        public int ColumnIndex { get; set; }
        public double Score { get; set; }
        public IReadOnlyList<string> Reasons { get; set; } = Array.Empty<string>();
    }

    public sealed class SupplierImportFieldDecisionTrace
    {
        public string Field { get; set; } = string.Empty;
        public int? SelectedColumnIndex { get; set; }
        public string Confidence { get; set; } = "low";
        public string Reason { get; set; } = "not-evaluated";
        public List<SupplierImportColumnCandidateTrace> Candidates { get; } = new List<SupplierImportColumnCandidateTrace>();
    }

    /// <summary>
    /// Bounded structural diagnostics for supplier-column detection. Candidate
    /// traces contain scores and reason codes only; worksheet values are never retained here.
    /// </summary>
    public sealed class SupplierImportDetectionTrace
    {
        public bool HasHeader { get; set; }
        public int DataRowIndex { get; set; } = -1;
        public string HeaderMode { get; set; } = "generated-no-data";
        public int SampleSize { get; set; }
        public List<int> HeaderRows { get; } = new List<int>();
        public List<SupplierImportFieldDecisionTrace> FieldDecisions { get; } = new List<SupplierImportFieldDecisionTrace>();
    }

    public sealed class SupplierExcelColumn : INotifyPropertyChanged
    {
        private string _canonicalKey = string.Empty;
        private bool _isEnabled;

        public event PropertyChangedEventHandler PropertyChanged;

        public int ColumnIndex { get; set; }
        public string OriginalHeader { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string CanonicalKey
        {
            get { return _canonicalKey; }
            set
            {
                var next = value ?? string.Empty;
                if (_canonicalKey == next) return;
                _canonicalKey = next;
                OnPropertyChanged();
            }
        }
        public string HeaderSource { get; set; } = "unknown";
        public string Confidence { get; set; } = "low";
        public string SampleValues { get; set; } = string.Empty;
        public bool IsEnabled
        {
            get { return _isEnabled; }
            set
            {
                if (_isEnabled == value) return;
                _isEnabled = value;
                OnPropertyChanged();
            }
        }
        public bool IsGenerated { get; set; }
        public bool RequiresExplicitMapping { get; set; }

        private bool _explicitlyIgnored;
        public bool IsExplicitlyIgnored
        {
            get { return _explicitlyIgnored; }
            set
            {
                if (_explicitlyIgnored == value) return;
                _explicitlyIgnored = value;
                OnPropertyChanged();
            }
        }

        private void OnPropertyChanged([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public sealed class SupplierExcelRow
    {
        private readonly List<string> _values;

        public SupplierExcelRow()
            : this(0, new List<string>())
        {
        }

        internal SupplierExcelRow(int rowNumber, List<string> values)
        {
            RowNumber = rowNumber;
            _values = values ?? new List<string>();
        }

        public int RowNumber { get; set; }
        public List<string> Values { get { return _values; } }
    }

    public sealed class SupplierImportAnalysis
    {
        public string SheetName { get; set; } = string.Empty;
        public List<SupplierExcelColumn> Columns { get; } = new List<SupplierExcelColumn>();
        public List<SupplierImportEditableRow> EditableRows { get; } = new List<SupplierImportEditableRow>();
        public List<SupplierImportProductRow> NewProducts { get; } = new List<SupplierImportProductRow>();
        public List<SupplierProductUpdate> UpdatedProducts { get; } = new List<SupplierProductUpdate>();
        public List<SupplierImportWarning> Warnings { get; } = new List<SupplierImportWarning>();
        public List<SupplierImportError> Errors { get; } = new List<SupplierImportError>();
        public int SourceRowCount { get; set; }
        public int DroppedSummaryRows { get; set; }
        public bool HasHeader { get; set; }
        public int DataRowIndex { get; set; }
        public int HeaderRowNumber { get; set; }
        public int SkippedMetadataRows { get; set; }
        public SupplierImportDetectionTrace DetectionTrace { get; set; } = new SupplierImportDetectionTrace();
        public bool CanApply { get { return Errors.Count == 0; } }
    }

    public sealed class SupplierImportWarning
    {
        public SupplierImportWarning()
        {
        }

        public SupplierImportWarning(string message, IReadOnlyList<int> rows)
        {
            Message = message ?? string.Empty;
            Rows = rows ?? Array.Empty<int>();
        }

        public string Message { get; set; } = string.Empty;
        public IReadOnlyList<int> Rows { get; set; } = Array.Empty<int>();
    }

    public sealed class SupplierImportError
    {
        public SupplierImportError()
        {
        }

        public SupplierImportError(string message, int rowIndex, string barcode)
        {
            Message = message ?? string.Empty;
            RowIndex = rowIndex;
            Barcode = barcode ?? string.Empty;
        }

        public string Message { get; set; } = string.Empty;
        public int RowIndex { get; set; }
        public string Barcode { get; set; } = string.Empty;
    }

    public sealed class SupplierProductUpdate
    {
        public SupplierImportProductRow Existing { get; set; }
        public SupplierImportProductRow Updated { get; set; }
    }

    public sealed class SupplierImportSyncPreview
    {
        public string OperationCreatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        public SupplierImportSyncSummary Summary { get; set; } = new SupplierImportSyncSummary();
        public List<SupplierImportProductRow> NewProducts { get; } = new List<SupplierImportProductRow>();
        public List<SupplierImportSyncRow> UpdatedProducts { get; } = new List<SupplierImportSyncRow>();
        public List<SupplierImportSyncRow> NoChangeRows { get; } = new List<SupplierImportSyncRow>();
        public List<SupplierImportSyncSkippedRow> SkippedRows { get; } = new List<SupplierImportSyncSkippedRow>();
        public List<SupplierImportWarning> Warnings { get; } = new List<SupplierImportWarning>();
        public List<SupplierImportError> Errors { get; } = new List<SupplierImportError>();
        public List<SupplierImportEditableRow> FinalRows { get; } = new List<SupplierImportEditableRow>();
        public List<SupplierImportEditableRow> ValidatedRows { get; } = new List<SupplierImportEditableRow>();
        public List<SupplierImportApplyExpectation> ApplyExpectations { get; } = new List<SupplierImportApplyExpectation>();
        public SupplierImportApplyContextExpectation ApplyContext { get; set; } =
            new SupplierImportApplyContextExpectation();
        public string Fingerprint { get; set; } = string.Empty;
        public bool CanApply
        {
            get { return Errors.Count == 0 && Summary.NonSkippedRows > 0; }
        }
    }

    /// <summary>
    /// Step 4 shop/account baseline used only for apply-time transactional
    /// revalidation. Like the per-product expectations, it is deliberately
    /// excluded from the Android-parity preview fingerprint.
    /// </summary>
    public sealed class SupplierImportApplyContextExpectation
    {
        public bool IsCaptured { get; set; }
        public string ShopId { get; set; } = string.Empty;
        public string ShopCode { get; set; } = string.Empty;
        public long TransitionEpoch { get; set; }
    }

    /// <summary>
    /// Target-scoped Step 4 database baseline used only for apply-time
    /// transactional revalidation. It is intentionally separate from the
    /// Android-parity preview fingerprint so the established fingerprint
    /// contract remains byte-for-byte stable.
    /// </summary>
    public sealed class SupplierImportApplyExpectation
    {
        public int RowNumber { get; set; }
        public string Barcode { get; set; } = string.Empty;
        public bool Exists { get; set; }
        public long ProductId { get; set; }
        public bool IsActive { get; set; }
        public bool HasMeta { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public long RetailPrice { get; set; }
        public string ItemNumber { get; set; } = string.Empty;
        public string SecondProductName { get; set; } = string.Empty;
        public int PurchasePrice { get; set; }
        public decimal Quantity { get; set; }
        public int? SupplierId { get; set; }
        public string Supplier { get; set; } = string.Empty;
        public int? CategoryId { get; set; }
        public string Category { get; set; } = string.Empty;
    }

    public sealed class SupplierImportSyncSummary
    {
        public int TotalRows { get; set; }
        public int NonSkippedRows { get; set; }
        public int NewProducts { get; set; }
        public int UpdatedProducts { get; set; }
        public int NoChangeRows { get; set; }
        public int SkippedRows { get; set; }
        public int WarningCount { get; set; }
        public int ErrorCount { get; set; }
    }

    public sealed class SupplierImportSyncRow
    {
        public int RowNumber { get; set; }
        public string Barcode { get; set; } = string.Empty;
        public SupplierImportProductRow Existing { get; set; }
        public SupplierImportProductRow Updated { get; set; }
        public List<SupplierImportSyncUpdateDiff> Diffs { get; } = new List<SupplierImportSyncUpdateDiff>();
        public string DiffSummary
        {
            get
            {
                if (Diffs.Count == 0) return string.Empty;
                var parts = new List<string>();
                foreach (var diff in Diffs)
                    parts.Add(diff.Field + ": " + diff.Before + " -> " + diff.After);
                return string.Join("; ", parts);
            }
        }
    }

    public sealed class SupplierImportSyncSkippedRow
    {
        public int RowNumber { get; set; }
        public string Barcode { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public string ItemNumber { get; set; } = string.Empty;
        public string SecondProductName { get; set; } = string.Empty;
    }

    public sealed class SupplierImportSyncUpdateDiff
    {
        public string Field { get; set; } = string.Empty;
        public string Before { get; set; } = string.Empty;
        public string After { get; set; } = string.Empty;
    }

    public sealed class SupplierImportProductRow
    {
        public int RowNumber { get; set; }
        public string Barcode { get; set; } = string.Empty;
        public string ItemNumber { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public string SecondProductName { get; set; } = string.Empty;
        public string PurchasePrice { get; set; } = string.Empty;
        public string RetailPrice { get; set; } = string.Empty;
        public string Quantity { get; set; } = string.Empty;
        public string Supplier { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
    }

    public sealed class SupplierImportEditableRow : INotifyPropertyChanged
    {
        private bool _isSkipped;
        private string _barcode = string.Empty;
        private string _itemNumber = string.Empty;
        private string _productName = string.Empty;
        private string _secondProductName = string.Empty;
        private string _purchasePrice = string.Empty;
        private string _retailPrice = string.Empty;
        private string _quantity = string.Empty;
        private string _supplier = string.Empty;
        private string _category = string.Empty;

        public event PropertyChangedEventHandler PropertyChanged;

        public int RowNumber { get; set; }
        public bool Exists { get; set; }
        public bool IsSkipped
        {
            get { return _isSkipped; }
            set
            {
                if (_isSkipped == value) return;
                _isSkipped = value;
                OnPropertyChanged();
            }
        }
        public string Barcode
        {
            get { return _barcode; }
            set { SetString(ref _barcode, value); }
        }
        public string ItemNumber
        {
            get { return _itemNumber; }
            set { SetString(ref _itemNumber, value); }
        }
        public string ProductName
        {
            get { return _productName; }
            set { SetString(ref _productName, value); }
        }
        public string SecondProductName
        {
            get { return _secondProductName; }
            set { SetString(ref _secondProductName, value); }
        }
        public string PurchasePrice
        {
            get { return _purchasePrice; }
            set { SetString(ref _purchasePrice, value); }
        }
        public string RetailPrice
        {
            get { return _retailPrice; }
            set { SetString(ref _retailPrice, value); }
        }
        public string Quantity
        {
            get { return _quantity; }
            set { SetString(ref _quantity, value); }
        }
        public string Supplier
        {
            get { return _supplier; }
            set { SetString(ref _supplier, value); }
        }
        public string Category
        {
            get { return _category; }
            set { SetString(ref _category, value); }
        }
        public bool HasItemNumberSource { get; set; }
        public bool HasProductNameSource { get; set; }
        public bool HasSecondProductNameSource { get; set; }
        public bool HasPurchasePriceSource { get; set; }
        public bool HasRetailPriceSource { get; set; }
        public bool HasQuantitySource { get; set; }
        // Only a supplier delivery is additive. Counts and persisted recovery snapshots are absolute.
        [System.Runtime.Serialization.IgnoreDataMember]
        public bool IsDeliveryQuantity { get; set; }
        public bool HasSupplierSource { get; set; }
        public bool HasCategorySource { get; set; }
        public bool RetailPriceMissingButPurchasePresent { get; set; }

        private void SetString(ref string field, string value, [CallerMemberName] string name = null)
        {
            var next = value ?? string.Empty;
            if (field == next) return;
            field = next;
            OnPropertyChanged(name);
        }

        private void OnPropertyChanged([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}

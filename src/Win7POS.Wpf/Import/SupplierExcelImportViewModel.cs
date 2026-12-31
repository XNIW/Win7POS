using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using Win7POS.Core.Import;
using Win7POS.Data.Import;
using Win7POS.Wpf.Infrastructure;
using Win7POS.Wpf.Localization;

namespace Win7POS.Wpf.Import
{
    public sealed class SupplierExcelImportViewModel : INotifyPropertyChanged
    {
        private readonly SupplierExcelImportWorkflowService _service;
        private readonly ISupplierExcelFileDialogService _fileDialogService;
        private readonly ISupplierExcelCompletionDialogService _completionDialogService;
        private readonly FileLogger _logger = new FileLogger("SupplierExcelImportViewModel");
        private CancellationTokenSource _operationCancellation;
        private int _stepIndex;
        private string _selectedPath = string.Empty;
        private string _status = string.Empty;
        private string _markupPercent = "30";
        private int _roundTo = 100;
        private bool _applyOnlyEmptyRetailPrice = true;
        private ImportSource _source;
        private readonly HashSet<int> _manualColumns = new HashSet<int>();
        private bool _mappingChanged;
        private bool _isBusy;
        private bool _isSyncPreviewStale;
        private string _syncSearchText = string.Empty;
        private SupplierImportAnalysis _analysis;
        private SupplierImportSyncPreview _syncPreview;

        public SupplierExcelImportViewModel(
            SupplierExcelImportWorkflowService service = null,
            ISupplierExcelFileDialogService fileDialogService = null,
            ISupplierExcelCompletionDialogService completionDialogService = null)
        {
            _service = service ?? new SupplierExcelImportWorkflowService(() => false);
            _fileDialogService = fileDialogService ?? new SupplierExcelFileDialogService();
            _completionDialogService = completionDialogService ?? new SupplierExcelCompletionDialogService();
            InitializeSyncViews();
            ColumnKeyOptions = new ObservableCollection<string>(new[] { string.Empty }.Concat(AndroidImportKeys.AllKeys));
            BrowseCommand = new RelayCommand(Browse, () => !IsBusy && StepIndex == 0);
            AnalyzeCommand = new AsyncRelayCommand(AnalyzeAsync, () => !IsBusy && File.Exists(SelectedPath));
            ToggleIgnoreCommand = new RelayCommand(ToggleIgnore,
                parameter => !IsBusy && IsStep2 && parameter is SupplierExcelColumn column &&
                    column.RequiresExplicitMapping && Columns.Contains(column));
            BackCommand = new RelayCommand(Back, () => !IsBusy && StepIndex > 0);
            NextCommand = new AsyncRelayCommand(NextAsync, () => !IsBusy && StepIndex == 1 && CanProceedToStep3);
            SyncPreviewCommand = new AsyncRelayCommand(BuildSyncPreviewAsync, () => !IsBusy && StepIndex == 2 && EditableRows.Count > 0);
            ApplyCommand = new AsyncRelayCommand(ApplyAsync, () => !IsBusy && StepIndex == 3 && CanApply);
            ApplyMarkupCommand = new RelayCommand(ApplyMarkup, () => !IsBusy && StepIndex == 2 && EditableRows.Count > 0);
            CancelCommand = new RelayCommand(Cancel, () => !IsBusy || _operationCancellation != null);
            Status = PosLocalization.T("supplierExcelImport.statusChooseFile");
        }

        public event PropertyChangedEventHandler PropertyChanged;
        public event Action<bool> RequestClose;
        public SupplierExcelApplyUiResult LastApplyResult { get; private set; }

        public ObservableCollection<string> ColumnKeyOptions { get; }
        public ObservableCollection<int> RoundToOptions { get; } = new ObservableCollection<int>(new[] { 10, 50, 100 });
        public ObservableCollection<SupplierExcelColumn> Columns { get; } = new ObservableCollection<SupplierExcelColumn>();
        public ObservableCollection<SupplierImportEditableRow> EditableRows { get; } = new ObservableCollection<SupplierImportEditableRow>();
        public ObservableCollection<SupplierImportIssueDisplayRow> Warnings { get; } = new ObservableCollection<SupplierImportIssueDisplayRow>();
        public ObservableCollection<SupplierImportIssueDisplayRow> Errors { get; } = new ObservableCollection<SupplierImportIssueDisplayRow>();
        public ObservableCollection<SupplierImportProductRow> SyncNewProducts { get; } = new ObservableCollection<SupplierImportProductRow>();
        public ObservableCollection<SupplierImportSyncRow> SyncUpdatedProducts { get; } = new ObservableCollection<SupplierImportSyncRow>();
        public ObservableCollection<SupplierImportSyncRow> SyncNoChangeRows { get; } = new ObservableCollection<SupplierImportSyncRow>();
        public ObservableCollection<SupplierImportSyncSkippedRow> SyncSkippedRows { get; } = new ObservableCollection<SupplierImportSyncSkippedRow>();
        public ObservableCollection<SupplierImportIssueDisplayRow> SyncWarnings { get; } = new ObservableCollection<SupplierImportIssueDisplayRow>();
        public ObservableCollection<SupplierImportIssueDisplayRow> SyncErrors { get; } = new ObservableCollection<SupplierImportIssueDisplayRow>();
        public ICollectionView SyncNewProductsView { get; private set; }
        public ICollectionView SyncUpdatedProductsView { get; private set; }
        public ICollectionView SyncNoChangeRowsView { get; private set; }
        public ICollectionView SyncSkippedRowsView { get; private set; }
        public ICollectionView SyncWarningsView { get; private set; }
        public ICollectionView SyncErrorsView { get; private set; }

        public ICommand BrowseCommand { get; }
        public ICommand AnalyzeCommand { get; }
        public ICommand ToggleIgnoreCommand { get; }
        public ICommand BackCommand { get; }
        public ICommand NextCommand { get; }
        public ICommand SyncPreviewCommand { get; }
        public ICommand ApplyCommand { get; }
        public ICommand ApplyMarkupCommand { get; }
        public ICommand CancelCommand { get; }

        public int StepIndex
        {
            get { return _stepIndex; }
            set
            {
                if (_stepIndex == value) return;
                _stepIndex = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsStep1));
                OnPropertyChanged(nameof(IsStep2));
                OnPropertyChanged(nameof(IsStep3));
                OnPropertyChanged(nameof(IsStep4));
                RaiseCanExecuteChanged();
            }
        }

        public bool IsStep1 { get { return StepIndex == 0; } }
        public bool IsStep2 { get { return StepIndex == 1; } }
        public bool IsStep3 { get { return StepIndex == 2; } }
        public bool IsStep4 { get { return StepIndex == 3; } }

        public string SelectedPath
        {
            get { return _selectedPath; }
            set
            {
                if (SelectedPath == (value ?? string.Empty)) return;
                _operationCancellation?.Cancel();
                _selectedPath = value ?? string.Empty;
                ClearAnalysis();
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedFileName));
                RaiseCanExecuteChanged();
            }
        }

        public string SelectedFileName
        {
            get { return string.IsNullOrWhiteSpace(SelectedPath) ? "" : Path.GetFileName(SelectedPath); }
        }

        public string Status
        {
            get { return _status; }
            set { _status = value ?? string.Empty; OnPropertyChanged(); }
        }

        public bool IsBusy
        {
            get { return _isBusy; }
            set
            {
                if (_isBusy == value) return;
                _isBusy = value;
                OnPropertyChanged();
                RaiseCanExecuteChanged();
            }
        }

        public SupplierImportAnalysis Analysis
        {
            get { return _analysis; }
            private set
            {
                _analysis = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(NewProductsCount));
                OnPropertyChanged(nameof(UpdatedProductsCount));
                OnPropertyChanged(nameof(WarningsCount));
                OnPropertyChanged(nameof(ErrorsCount));
                OnPropertyChanged(nameof(SelectedSheetName));
                OnPropertyChanged(nameof(HeaderSummary));
                OnPropertyChanged(nameof(RowSummary));
                OnPropertyChanged(nameof(IssueSummary));
                OnPropertyChanged(nameof(MissingNewRetailPriceCount));
                OnPropertyChanged(nameof(MissingBarcodeCount));
                OnPropertyChanged(nameof(MissingNewIdentityCount));
                OnPropertyChanged(nameof(InvalidNumberCount));
                OnPropertyChanged(nameof(SkippedRowsCount));
                OnPropertyChanged(nameof(CanProceedToStep3));
                OnPropertyChanged(nameof(CanApply));
                OnPropertyChanged(nameof(HasRetailPriceWarning));
                OnPropertyChanged(nameof(HasBarcodeWarning));
                OnPropertyChanged(nameof(HasIdentityWarning));
                OnPropertyChanged(nameof(HasInvalidNumberWarning));
                RaiseCanExecuteChanged();
            }
        }

        public SupplierImportSyncPreview SyncPreview
        {
            get { return _syncPreview; }
            private set
            {
                _syncPreview = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SyncNewProductsCount));
                OnPropertyChanged(nameof(SyncUpdatedProductsCount));
                OnPropertyChanged(nameof(SyncNoChangeRowsCount));
                OnPropertyChanged(nameof(SyncSkippedRowsCount));
                OnPropertyChanged(nameof(SyncWarningsCount));
                OnPropertyChanged(nameof(SyncErrorsCount));
                OnPropertyChanged(nameof(SyncTotalRowsCount));
                OnPropertyChanged(nameof(SyncCanApply));
                OnPropertyChanged(nameof(CanApply));
                RaiseCanExecuteChanged();
            }
        }

        public int NewProductsCount { get { return Analysis == null ? 0 : Analysis.NewProducts.Count; } }
        public int UpdatedProductsCount { get { return Analysis == null ? 0 : Analysis.UpdatedProducts.Count; } }
        public int WarningsCount { get { return Analysis == null ? 0 : Analysis.Warnings.Count; } }
        public int ErrorsCount { get { return Analysis == null ? 0 : Analysis.Errors.Count; } }
        public int SyncNewProductsCount { get { return SyncPreview == null ? 0 : SyncPreview.Summary.NewProducts; } }
        public int SyncUpdatedProductsCount { get { return SyncPreview == null ? 0 : SyncPreview.Summary.UpdatedProducts; } }
        public int SyncNoChangeRowsCount { get { return SyncPreview == null ? 0 : SyncPreview.Summary.NoChangeRows; } }
        public int SyncSkippedRowsCount { get { return SyncPreview == null ? 0 : SyncPreview.Summary.SkippedRows; } }
        public int SyncWarningsCount { get { return SyncPreview == null ? 0 : SyncPreview.Summary.WarningCount; } }
        public int SyncErrorsCount { get { return SyncPreview == null ? 0 : SyncPreview.Summary.ErrorCount; } }
        public int SyncTotalRowsCount { get { return SyncPreview == null ? 0 : SyncPreview.Summary.TotalRows; } }
        public string SyncSearchText
        {
            get { return _syncSearchText; }
            set
            {
                var next = value ?? string.Empty;
                if (_syncSearchText == next) return;
                _syncSearchText = next;
                OnPropertyChanged();
                RefreshSyncFilters();
            }
        }
        public bool SyncCanApply { get { return SyncPreview != null && SyncPreview.CanApply && !IsSyncPreviewStale; } }
        public bool IsSyncPreviewStale
        {
            get { return _isSyncPreviewStale; }
            private set
            {
                if (_isSyncPreviewStale == value) return;
                _isSyncPreviewStale = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SyncCanApply));
                OnPropertyChanged(nameof(CanApply));
                RaiseCanExecuteChanged();
            }
        }
        public string SelectedSheetName { get { return Analysis == null ? string.Empty : Analysis.SheetName; } }
        public string HeaderSummary
        {
            get
            {
                if (Analysis == null) return string.Empty;
                return Analysis.HasHeader
                    ? PosLocalization.F("supplierExcelImport.headerDetected", Analysis.HeaderRowNumber)
                    : PosLocalization.T("supplierExcelImport.headerGenerated");
            }
        }
        public string RowSummary
        {
            get
            {
                if (Analysis == null) return string.Empty;
                return PosLocalization.F(
                    "supplierExcelImport.rowSummary",
                    Analysis.SourceRowCount,
                    Analysis.SkippedMetadataRows,
                    Analysis.DroppedSummaryRows);
            }
        }
        public string IssueSummary
        {
            get
            {
                if (Analysis == null) return string.Empty;
                return PosLocalization.F("supplierExcelImport.issueSummary", WarningsCount, ErrorsCount);
            }
        }
        public int MissingNewRetailPriceCount
        {
            get { return EditableRows.Count(row => row != null && !row.IsSkipped && !row.Exists && string.IsNullOrWhiteSpace(row.RetailPrice)); }
        }
        public int MissingBarcodeCount
        {
            get { return EditableRows.Count(row => row != null && !row.IsSkipped && string.IsNullOrWhiteSpace(row.Barcode)); }
        }
        public int MissingNewIdentityCount
        {
            get
            {
                return EditableRows.Count(row =>
                    row != null &&
                    !row.IsSkipped &&
                    !row.Exists &&
                    string.IsNullOrWhiteSpace(row.ProductName) &&
                    string.IsNullOrWhiteSpace(row.SecondProductName) &&
                    string.IsNullOrWhiteSpace(row.ItemNumber));
            }
        }
        public int SkippedRowsCount
        {
            get { return EditableRows.Count(row => row != null && row.IsSkipped); }
        }
        public int InvalidNumberCount
        {
            get
            {
                return EditableRows.Count(row =>
                    row != null &&
                    !row.IsSkipped &&
                    (IsInvalidPrice(row.PurchasePrice, true) ||
                        IsInvalidPrice(row.RetailPrice, false) ||
                        !string.IsNullOrWhiteSpace(row.Quantity) && !Win7POS.Core.Models.StockQuantityPolicy.TryParseImport(row.Quantity, out _)));
            }
        }
        public bool CanProceedToStep3
        {
            get
            {
                return Analysis != null && (_mappingChanged || Analysis.Errors.Count == 0) &&
                    !Analysis.Columns.Any(NeedsMapping) &&
                    Analysis.Columns.Any(c =>
                        c != null &&
                        c.IsEnabled &&
                        string.Equals(c.CanonicalKey, AndroidImportKeys.Barcode, StringComparison.Ordinal) &&
                        !string.Equals(c.HeaderSource, "generated", StringComparison.OrdinalIgnoreCase));
            }
        }
        public bool CanApply
        {
            get
            {
                return StepIndex == 3 && SyncCanApply && LastApplyResult?.Success != true;
            }
        }
        public bool HasRetailPriceWarning
        {
            get
            {
                return Analysis != null &&
                    EditableRows.Any(row => row != null && !row.IsSkipped && row.RetailPriceMissingButPurchasePresent);
            }
        }
        public bool HasBarcodeWarning
        {
            get { return MissingBarcodeCount > 0; }
        }
        public bool HasIdentityWarning
        {
            get { return MissingNewIdentityCount > 0; }
        }
        public bool HasInvalidNumberWarning
        {
            get { return InvalidNumberCount > 0; }
        }

        public string MarkupPercent
        {
            get { return _markupPercent; }
            set { _markupPercent = value ?? string.Empty; OnPropertyChanged(); RaiseCanExecuteChanged(); }
        }

        public int RoundTo
        {
            get { return _roundTo; }
            set { _roundTo = value <= 0 ? 1 : value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
        }

        public bool ApplyOnlyEmptyRetailPrice
        {
            get { return _applyOnlyEmptyRetailPrice; }
            set { _applyOnlyEmptyRetailPrice = value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
        }

        private void Browse()
        {
            var fileName = _fileDialogService.SelectSupplierExcelFile();
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                SelectedPath = fileName;
                Status = PosLocalization.F("supplierExcelImport.statusFileSelected", SelectedFileName);
            }
        }

        private async Task AnalyzeAsync()
        {
            if (!File.Exists(SelectedPath))
            {
                Status = PosLocalization.T("supplierExcelImport.statusSelectFileFirst");
                return;
            }

            var cancellation = new CancellationTokenSource();
            _operationCancellation = cancellation;
            IsBusy = true;
            Status = PosLocalization.T("supplierExcelImport.statusAnalyzing");
            try
            {
                // Keep the last successful source even if this analysis is cancelled.
                // Never promote untouched suggestions to manual overrides.
                var manualColumns = Columns.Where(c => _manualColumns.Contains(c.ColumnIndex));
                var overrides = manualColumns.ToDictionary(c => c.ColumnIndex, c => c.IsExplicitlyIgnored
                    ? SupplierImportAnalyzer.IgnoreColumnOverride
                    : c.IsEnabled ? (c.CanonicalKey ?? string.Empty) : string.Empty);
                var path = SelectedPath;
                _mappingChanged = true;
                InvalidateSyncPreview();
                var locked = await Task.Run(() =>
                {
                    var stream = ImportSource.Capture(path, cancellation.Token, out var source);
                    return (stream, source);
                }, cancellation.Token).ConfigureAwait(true);
                SupplierImportAnalysis result;
                var sameSource = locked.source.Matches(_source);
                using (locked.stream)
                    result = await _service.AnalyzeAsync(path, sameSource ? overrides : null, cancellation.Token).ConfigureAwait(true);
                cancellation.Token.ThrowIfCancellationRequested();
                if (!sameSource) _manualColumns.Clear();
                _mappingChanged = false;
                _source = locked.source;
                ApplyAnalysis(result);
                StepIndex = 1;
                Status = Errors.FirstOrDefault()?.Message ?? PosLocalization.F(
                    "supplierExcelImport.statusAnalysisComplete",
                    SelectedSheetName.Length == 0
                        ? PosLocalization.T("common.unavailableShort")
                        : SelectedSheetName);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Status = PosLocalization.T("supplierExcelImport.statusAnalysisCancelled");
            }
            catch (SupplierExcelImportException ex)
            {
                _logger.LogError(ex, "Supplier Excel analyze rejected");
                Status = PosLocalization.F(
                    "supplierExcelImport.statusAnalyzeError",
                    LocalizedReaderError(ex.Code));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Supplier Excel analyze failed");
                Status = PosLocalization.F(
                    "supplierExcelImport.statusAnalyzeError",
                    PosLocalization.T("supplierExcelImport.errorGeneric"));
            }
            finally
            {
                if (ReferenceEquals(_operationCancellation, cancellation))
                    _operationCancellation = null;
                cancellation.Dispose();
                IsBusy = false;
            }
        }

        private void Cancel()
        {
            if (!IsBusy)
            {
                RequestClose?.Invoke(false);
                return;
            }

            var cancellation = _operationCancellation;
            if (cancellation == null || cancellation.IsCancellationRequested)
                return;
            Status = PosLocalization.T("supplierExcelImport.statusOperationCancelling");
            cancellation.Cancel();
        }

        private static string LocalizedReaderError(string code)
        {
            switch (code ?? string.Empty)
            {
                case SupplierExcelImportErrorCodes.FileTooLarge:
                    return PosLocalization.T("supplierExcelImport.errorFileTooLarge");
                case SupplierExcelImportErrorCodes.RowLimitExceeded:
                    return PosLocalization.T("supplierExcelImport.errorRowLimit");
                case SupplierExcelImportErrorCodes.ColumnLimitExceeded:
                    return PosLocalization.T("supplierExcelImport.errorColumnLimit");
                case SupplierExcelImportErrorCodes.CellLimitExceeded:
                    return PosLocalization.T("supplierExcelImport.errorCellLimit");
                case SupplierExcelImportErrorCodes.CellTextTooLarge:
                    return PosLocalization.T("supplierExcelImport.errorCellText");
                default:
                    return PosLocalization.T("supplierExcelImport.errorCorruptOrUnsupported");
            }
        }

        private async Task ApplyAsync()
        {
            if (IsBusy || _mappingChanged || LastApplyResult?.Success == true) return;
            if (SyncPreview == null)
            {
                Status = PosLocalization.T("supplierExcelImport.recalculateBeforeApply");
                return;
            }
            if (IsSyncPreviewStale)
            {
                Status = PosLocalization.T("supplierExcelImport.syncPreviewStale");
                return;
            }
            if (!SyncPreview.CanApply)
            {
                Status = PosLocalization.T("supplierExcelImport.previewHasErrors");
                return;
            }

            var cancellation = new CancellationTokenSource();
            _operationCancellation = cancellation;
            IsBusy = true;
            Status = PosLocalization.T("supplierExcelImport.statusApplying");
            try
            {
                using var input = await Task.Run(() => _source?.Verify(cancellation.Token), cancellation.Token).ConfigureAwait(true);
                cancellation.Token.ThrowIfCancellationRequested();
                if (IsSyncPreviewStale || _mappingChanged) return;
                var apply = await _service.ApplyAsync(SyncPreview, false, SelectedFileName, cancellation.Token).ConfigureAwait(true);
                LastApplyResult = apply;
                Status = apply.Summary;
                _completionDialogService.ShowCompletion(PosLocalization.T("supplierExcelImport.title"), apply.Summary);
                RequestClose?.Invoke(true);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Status = PosLocalization.T("supplierExcelImport.statusOperationCancelled");
            }
            catch (Exception ex) when (ex is IOException || ex.Message == PosLocalization.T("import.previewStale"))
            {
                InvalidateSyncPreview();
                Status = PosLocalization.T("import.previewStale");
            }
            catch (SupplierExcelImportWorkflowException ex)
            {
                _logger.LogError(ex, "Supplier Excel apply rejected");
                Status = ex.OperatorMessage;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Supplier Excel apply failed");
                Status = PosLocalization.T("supplierExcelImport.applyFailedFriendly");
            }
            finally
            {
                if (ReferenceEquals(_operationCancellation, cancellation)) _operationCancellation = null;
                cancellation.Dispose();
                IsBusy = false;
            }
        }

        private void Back()
        {
            if (StepIndex == 3) ClearSyncPreview();
            if (StepIndex > 0) StepIndex -= 1;
        }

        private async Task NextAsync()
        {
            if (StepIndex != 1) return;
            var previous = _source;
            if (_mappingChanged || _source == null)
                await AnalyzeAsync().ConfigureAwait(true);
            if (_mappingChanged || _source == null || !_source.Matches(previous)) return;
            if (Analysis != null && CanProceedToStep3) StepIndex = 2;
            else Status = Errors.FirstOrDefault()?.Message ?? PosLocalization.T("supplierExcelImport.mapBarcodeBeforeContinue");
        }

        private async Task BuildSyncPreviewAsync()
        {
            var cancellation = new CancellationTokenSource();
            _operationCancellation = cancellation;
            IsBusy = true;
            Status = PosLocalization.T("supplierExcelImport.statusCalculatingSync");
            try
            {
                if (_mappingChanged) { Status = PosLocalization.T("import.analyzeFirst"); return; }
                using var input = await Task.Run(() => _source?.Verify(cancellation.Token), cancellation.Token).ConfigureAwait(true);
                var preview = await _service.BuildSyncPreviewAsync(EditableRows.ToList(), cancellation.Token).ConfigureAwait(true);
                cancellation.Token.ThrowIfCancellationRequested();
                ApplySyncPreview(preview);
                IsSyncPreviewStale = false;
                StepIndex = 3;
                Status = preview.CanApply
                    ? PosLocalization.T("supplierExcelImport.statusSyncReady")
                    : PosLocalization.T("supplierExcelImport.statusSyncReadyWithErrors");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Status = PosLocalization.T("supplierExcelImport.statusOperationCancelled");
            }
            catch (Exception ex) when (ex is IOException || ex.Message == PosLocalization.T("import.previewStale"))
            {
                _mappingChanged = true;
                InvalidateSyncPreview();
                Status = PosLocalization.T("import.previewStale");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Supplier Excel sync preview failed");
                Status = PosLocalization.F(
                    "supplierExcelImport.statusSyncError",
                    PosLocalization.T("app.genericErrorCheckLog"));
            }
            finally
            {
                if (ReferenceEquals(_operationCancellation, cancellation)) _operationCancellation = null;
                cancellation.Dispose();
                IsBusy = false;
            }
        }

        private bool _batchPricing;

        private void ApplyMarkup()
        {
            double markup;
            if (!double.TryParse((MarkupPercent ?? string.Empty).Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out markup) ||
                double.IsNaN(markup) || double.IsInfinity(markup))
            {
                Status = PosLocalization.T("supplierExcelImport.invalidMarkup");
                return;
            }

            int changed;
            _batchPricing = true;
            try
            {
                changed = SupplierRetailPriceHelper.ApplyMarkupToRetailPriceRows(
                    EditableRows.Where(row => row != null && !row.IsSkipped),
                    markup, RoundTo, ApplyOnlyEmptyRetailPrice);
            }
            finally
            {
                _batchPricing = false;
                InvalidateSyncPreview();
                NotifyRowCounts();
            }
            Status = PosLocalization.F("supplierExcelImport.markupApplied", changed);
        }

        private void DetachRows()
        {
            foreach (var col in Columns) col.PropertyChanged -= Column_PropertyChanged;
            foreach (var row in EditableRows) row.PropertyChanged -= EditableRow_PropertyChanged;
        }

        private void ClearAnalysis()
        {
            DetachRows();
            _source = null;
            _manualColumns.Clear();
            LastApplyResult = null;
            _mappingChanged = false;
            Analysis = null;
            Columns.Clear();
            EditableRows.Clear();
            Warnings.Clear();
            Errors.Clear();
            ClearSyncPreview();
            StepIndex = 0;
        }

        private void ApplyAnalysis(SupplierImportAnalysis analysis)
        {
            DetachRows();
            Analysis = analysis;
            Columns.Clear();
            EditableRows.Clear();
            Warnings.Clear();
            Errors.Clear();
            ClearSyncPreview();

            foreach (var col in analysis.Columns)
            {
                col.PropertyChanged += Column_PropertyChanged;
                Columns.Add(col);
            }
            foreach (var row in analysis.EditableRows)
            {
                row.PropertyChanged += EditableRow_PropertyChanged;
                EditableRows.Add(row);
            }
            foreach (var warning in analysis.Warnings)
                Warnings.Add(SupplierImportIssueDisplayRow.FromWarning(warning));
            foreach (var error in analysis.Errors)
                Errors.Add(SupplierImportIssueDisplayRow.FromError(error));
            OnPropertyChanged(nameof(SelectedSheetName));
            OnPropertyChanged(nameof(HeaderSummary));
            OnPropertyChanged(nameof(RowSummary));
            OnPropertyChanged(nameof(IssueSummary));
            OnPropertyChanged(nameof(MissingNewRetailPriceCount));
            OnPropertyChanged(nameof(MissingBarcodeCount));
            OnPropertyChanged(nameof(MissingNewIdentityCount));
            OnPropertyChanged(nameof(InvalidNumberCount));
            OnPropertyChanged(nameof(SkippedRowsCount));
            OnPropertyChanged(nameof(CanProceedToStep3));
            OnPropertyChanged(nameof(CanApply));
            OnPropertyChanged(nameof(HasBarcodeWarning));
            OnPropertyChanged(nameof(HasIdentityWarning));
            OnPropertyChanged(nameof(HasInvalidNumberWarning));
            OnPropertyChanged(nameof(HasRetailPriceWarning));
            RaiseCanExecuteChanged();
        }

        private void ApplySyncPreview(SupplierImportSyncPreview preview)
        {
            SyncPreview = preview;
            SyncNewProducts.Clear();
            SyncUpdatedProducts.Clear();
            SyncNoChangeRows.Clear();
            SyncSkippedRows.Clear();
            SyncWarnings.Clear();
            SyncErrors.Clear();
            if (preview == null) return;
            foreach (var row in preview.NewProducts)
                SyncNewProducts.Add(row);
            foreach (var row in preview.UpdatedProducts)
                SyncUpdatedProducts.Add(row);
            foreach (var row in preview.NoChangeRows)
                SyncNoChangeRows.Add(row);
            foreach (var row in preview.SkippedRows)
                SyncSkippedRows.Add(row);
            foreach (var warning in preview.Warnings)
                SyncWarnings.Add(SupplierImportIssueDisplayRow.FromWarning(warning));
            foreach (var error in preview.Errors)
                SyncErrors.Add(SupplierImportIssueDisplayRow.FromError(error));
            RefreshSyncFilters();
            OnPropertyChanged(nameof(SyncNewProductsCount));
            OnPropertyChanged(nameof(SyncUpdatedProductsCount));
            OnPropertyChanged(nameof(SyncNoChangeRowsCount));
            OnPropertyChanged(nameof(SyncSkippedRowsCount));
            OnPropertyChanged(nameof(SyncWarningsCount));
            OnPropertyChanged(nameof(SyncErrorsCount));
            OnPropertyChanged(nameof(SyncTotalRowsCount));
            OnPropertyChanged(nameof(SyncCanApply));
            OnPropertyChanged(nameof(CanApply));
            RaiseCanExecuteChanged();
        }

        private void ClearSyncPreview()
        {
            SyncPreview = null;
            IsSyncPreviewStale = false;
            SyncNewProducts.Clear();
            SyncUpdatedProducts.Clear();
            SyncNoChangeRows.Clear();
            SyncSkippedRows.Clear();
            SyncWarnings.Clear();
            SyncErrors.Clear();
            SyncSearchText = string.Empty;
            RefreshSyncFilters();
        }

        private void InvalidateSyncPreview()
        {
            if (SyncPreview == null) return;
            IsSyncPreviewStale = true;
            Status = PosLocalization.T("supplierExcelImport.syncPreviewStale");
        }

        private static bool NeedsMapping(SupplierExcelColumn column) =>
            column.RequiresExplicitMapping && !column.IsExplicitlyIgnored &&
            (!column.IsEnabled || !AndroidImportKeys.AllKeys.Contains(column.CanonicalKey));

        private void ToggleIgnore(object parameter)
        {
            if (!ToggleIgnoreCommand.CanExecute(parameter)) return;
            var column = (SupplierExcelColumn)parameter;
            column.IsEnabled = false;
            column.CanonicalKey = string.Empty;
            column.IsExplicitlyIgnored = !column.IsExplicitlyIgnored;
        }

        private void Column_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e == null ||
                e.PropertyName == nameof(SupplierExcelColumn.CanonicalKey) ||
                e.PropertyName == nameof(SupplierExcelColumn.IsEnabled) ||
                e.PropertyName == nameof(SupplierExcelColumn.IsExplicitlyIgnored))
            {
                var column = (SupplierExcelColumn)sender;
                if (column.IsEnabled || !string.IsNullOrEmpty(column.CanonicalKey))
                    column.IsExplicitlyIgnored = false;
                _manualColumns.Add(column.ColumnIndex);
                _mappingChanged = true;
                _operationCancellation?.Cancel();
                InvalidateSyncPreview();
                if (NeedsMapping(column))
                    Status = PosLocalization.F("supplierExcelImport.issueAmbiguousRole", column.ColumnIndex + 1);
                OnPropertyChanged(nameof(CanProceedToStep3));
                RaiseCanExecuteChanged();
            }
        }

        private void EditableRow_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // Row bindings still update. Defer the full-list totals until the end of the batch.
            if (_batchPricing) return;
            if (e == null ||
                e.PropertyName == nameof(SupplierImportEditableRow.RetailPrice) ||
                e.PropertyName == nameof(SupplierImportEditableRow.Barcode) ||
                e.PropertyName == nameof(SupplierImportEditableRow.ItemNumber) ||
                e.PropertyName == nameof(SupplierImportEditableRow.ProductName) ||
                e.PropertyName == nameof(SupplierImportEditableRow.SecondProductName) ||
                e.PropertyName == nameof(SupplierImportEditableRow.PurchasePrice) ||
                e.PropertyName == nameof(SupplierImportEditableRow.Quantity) ||
                e.PropertyName == nameof(SupplierImportEditableRow.Supplier) ||
                e.PropertyName == nameof(SupplierImportEditableRow.Category) ||
                e.PropertyName == nameof(SupplierImportEditableRow.IsSkipped))
            {
                if (IsBusy) _operationCancellation?.Cancel();
                InvalidateSyncPreview();
                NotifyRowCounts();
            }
        }

        private void NotifyRowCounts()
        {
            OnPropertyChanged(nameof(MissingNewRetailPriceCount));
            OnPropertyChanged(nameof(MissingBarcodeCount));
            OnPropertyChanged(nameof(MissingNewIdentityCount));
            OnPropertyChanged(nameof(InvalidNumberCount));
            OnPropertyChanged(nameof(SkippedRowsCount));
            OnPropertyChanged(nameof(CanApply));
            OnPropertyChanged(nameof(HasBarcodeWarning));
            OnPropertyChanged(nameof(HasIdentityWarning));
            OnPropertyChanged(nameof(HasInvalidNumberWarning));
            OnPropertyChanged(nameof(HasRetailPriceWarning));
            RaiseCanExecuteChanged();
        }

        private void InitializeSyncViews()
        {
            SyncNewProductsView = CollectionViewSource.GetDefaultView(SyncNewProducts);
            SyncUpdatedProductsView = CollectionViewSource.GetDefaultView(SyncUpdatedProducts);
            SyncNoChangeRowsView = CollectionViewSource.GetDefaultView(SyncNoChangeRows);
            SyncSkippedRowsView = CollectionViewSource.GetDefaultView(SyncSkippedRows);
            SyncWarningsView = CollectionViewSource.GetDefaultView(SyncWarnings);
            SyncErrorsView = CollectionViewSource.GetDefaultView(SyncErrors);

            SyncNewProductsView.Filter = item => SyncProductMatches(item as SupplierImportProductRow);
            SyncUpdatedProductsView.Filter = item => SyncUpdateMatches(item as SupplierImportSyncRow);
            SyncNoChangeRowsView.Filter = item => SyncUpdateMatches(item as SupplierImportSyncRow);
            SyncSkippedRowsView.Filter = item => SyncSkippedMatches(item as SupplierImportSyncSkippedRow);
            SyncWarningsView.Filter = item => SyncWarningMatches(item as SupplierImportIssueDisplayRow);
            SyncErrorsView.Filter = item => SyncErrorMatches(item as SupplierImportIssueDisplayRow);
        }

        private void RefreshSyncFilters()
        {
            SyncNewProductsView?.Refresh();
            SyncUpdatedProductsView?.Refresh();
            SyncNoChangeRowsView?.Refresh();
            SyncSkippedRowsView?.Refresh();
            SyncWarningsView?.Refresh();
            SyncErrorsView?.Refresh();
        }

        private bool SyncProductMatches(SupplierImportProductRow row)
        {
            if (row == null) return false;
            var query = SyncSearchText.Trim();
            if (query.Length == 0) return true;
            return TextMatches(row.RowNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), query) ||
                TextMatches(row.Barcode, query) ||
                TextMatches(row.ItemNumber, query) ||
                TextMatches(row.ProductName, query) ||
                TextMatches(row.SecondProductName, query) ||
                TextMatches(row.PurchasePrice, query) ||
                TextMatches(row.RetailPrice, query) ||
                TextMatches(row.Quantity, query) ||
                TextMatches(row.Supplier, query) ||
                TextMatches(row.Category, query);
        }

        private bool SyncUpdateMatches(SupplierImportSyncRow row)
        {
            if (row == null) return false;
            var query = SyncSearchText.Trim();
            if (query.Length == 0) return true;
            return TextMatches(row.RowNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), query) ||
                TextMatches(row.Barcode, query) ||
                TextMatches(row.DiffSummary, query) ||
                SyncProductMatches(row.Existing) ||
                SyncProductMatches(row.Updated);
        }

        private bool SyncSkippedMatches(SupplierImportSyncSkippedRow row)
        {
            if (row == null) return false;
            var query = SyncSearchText.Trim();
            if (query.Length == 0) return true;
            return TextMatches(row.RowNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), query) ||
                TextMatches(row.Barcode, query) ||
                TextMatches(row.ItemNumber, query) ||
                TextMatches(row.ProductName, query);
        }

        private bool SyncWarningMatches(SupplierImportIssueDisplayRow warning)
        {
            if (warning == null) return false;
            var query = SyncSearchText.Trim();
            if (query.Length == 0) return true;
            return TextMatches(warning.Message, query) ||
                TextMatches(warning.SourceMessage, query) ||
                TextMatches(warning.RowsDisplay, query);
        }

        private bool SyncErrorMatches(SupplierImportIssueDisplayRow error)
        {
            if (error == null) return false;
            var query = SyncSearchText.Trim();
            if (query.Length == 0) return true;
            return TextMatches(error.Message, query) ||
                TextMatches(error.SourceMessage, query) ||
                TextMatches(error.Barcode, query) ||
                TextMatches(error.RowsDisplay, query);
        }

        private static bool TextMatches(string value, string query)
        {
            return !string.IsNullOrWhiteSpace(value) &&
                value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void OnPropertyChanged([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        private static bool IsInvalidPrice(string value, bool isPurchasePrice)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            return !SupplierImportAnalyzer.TryParsePrice(value, isPurchasePrice, out _);
        }

        private void RaiseCanExecuteChanged()
        {
            (BrowseCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (AnalyzeCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (ToggleIgnoreCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (BackCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (NextCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (SyncPreviewCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (ApplyCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (ApplyMarkupCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (CancelCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        public async Task<SupplierExcelViewModelSmokeResult> RunSmokeAsync()
        {
            BrowseCommand.Execute(null);
            if (string.IsNullOrWhiteSpace(SelectedPath) || !File.Exists(SelectedPath))
                throw new InvalidOperationException("Supplier Excel smoke did not select a valid file.");

            await AnalyzeAsync().ConfigureAwait(true);
            if (Analysis == null || StepIndex != 1)
                throw new InvalidOperationException("Supplier Excel smoke did not reach Analyze results.");

            await NextAsync().ConfigureAwait(true);
            if (StepIndex != 2)
                throw new InvalidOperationException("Supplier Excel smoke did not reach Step 3.");

            await BuildSyncPreviewAsync().ConfigureAwait(true);
            if (SyncPreview == null || StepIndex != 3 || !CanApply)
                throw new InvalidOperationException("Supplier Excel smoke did not reach appliable Step 4.");

            await ApplyAsync().ConfigureAwait(true);
            if (LastApplyResult == null || !LastApplyResult.Success)
                throw new InvalidOperationException("Supplier Excel smoke did not apply successfully.");

            return new SupplierExcelViewModelSmokeResult
            {
                BackupPath = LastApplyResult.BackupPath,
                CatalogImportOutboxId = LastApplyResult.CatalogImportOutboxId,
                CatalogImportOutboxStatus = LastApplyResult.CatalogImportOutboxStatus,
                Inserted = LastApplyResult.Inserted,
                NoChange = LastApplyResult.NoChange,
                SelectedFileName = SelectedFileName,
                Status = Status,
                Updated = LastApplyResult.Updated
            };
        }

        private sealed class RelayCommand : ICommand
        {
            private readonly Action<object> _execute;
            private readonly Func<object, bool> _canExecute;

            public RelayCommand(Action execute, Func<bool> canExecute = null)
                : this(_ => execute(), _ => canExecute == null || canExecute()) { }

            public RelayCommand(Action<object> execute, Func<object, bool> canExecute)
            {
                _execute = execute;
                _canExecute = canExecute;
            }

            public bool CanExecute(object parameter) => _canExecute(parameter);

            public void Execute(object parameter) => _execute(parameter);

            public event EventHandler CanExecuteChanged;
            public void RaiseCanExecuteChanged()
            {
                CanExecuteChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private sealed class AsyncRelayCommand : ICommand
        {
            private readonly Func<Task> _execute;
            private readonly Func<bool> _canExecute;

            public AsyncRelayCommand(Func<Task> execute, Func<bool> canExecute = null)
            {
                _execute = execute;
                _canExecute = canExecute;
            }

            public bool CanExecute(object parameter)
            {
                return _canExecute == null || _canExecute();
            }

            public async void Execute(object parameter)
            {
                await _execute().ConfigureAwait(true);
            }

            public event EventHandler CanExecuteChanged;
            public void RaiseCanExecuteChanged()
            {
                CanExecuteChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public sealed class SupplierImportIssueDisplayRow
    {
        private const string InvalidNumberPrefix = "Valore numerico non valido per ";

        private SupplierImportIssueDisplayRow()
        {
        }

        public string Message { get; private set; } = string.Empty;
        public string SourceMessage { get; private set; } = string.Empty;
        public string RowsDisplay { get; private set; } = string.Empty;
        public string Barcode { get; private set; } = string.Empty;

        public static SupplierImportIssueDisplayRow FromWarning(SupplierImportWarning warning)
        {
            var source = warning?.Message ?? string.Empty;
            return new SupplierImportIssueDisplayRow
            {
                Message = Localize(source),
                SourceMessage = source,
                RowsDisplay = JoinRows(warning?.Rows),
                Barcode = string.Empty
            };
        }

        public static SupplierImportIssueDisplayRow FromError(SupplierImportError error)
        {
            var source = error?.Message ?? string.Empty;
            return new SupplierImportIssueDisplayRow
            {
                Message = Localize(source),
                SourceMessage = source,
                RowsDisplay = error != null && error.RowIndex > 0
                    ? error.RowIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : string.Empty,
                Barcode = error?.Barcode ?? string.Empty
            };
        }

        private static string JoinRows(IReadOnlyList<int> rows)
        {
            if (rows == null || rows.Count == 0) return string.Empty;
            return string.Join(", ", rows.Select(row =>
                row.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        private static string Localize(string sourceMessage)
        {
            var source = (sourceMessage ?? string.Empty).Trim();
            var issue = source.Split('|');
            if (issue.Length == 3 && issue[0] == "supplier_import_ambiguous_role")
                return PosLocalization.F("supplierExcelImport.issueAmbiguousRole", issue[2]);
            if (issue.Length == 3 && issue[0] == "supplier_import_ambiguous_columns")
                return PosLocalization.F("supplierExcelImport.issueAmbiguousColumns", issue[1], issue[2]);
            if (issue.Length == 3 && issue[0] == "supplier_import_invalid_price")
                return PosLocalization.F("supplierExcelImport.issueInvalidPrice", issue[1], issue[2]);
            if (issue.Length == 3 && issue[0] == "supplier_import_invalid_text")
                return PosLocalization.F("supplierExcelImport.issueInvalidText", issue[1], issue[2]);
            switch (source)
            {
                case "Colonna obbligatoria mancante: barcode":
                    return PosLocalization.T("supplierExcelImport.issueMissingBarcodeColumn");
                case "Barcode mancante: correggi barcode in Step 3 oppure seleziona Skip per ignorare la riga.":
                case "Barcode richiesto prima del Sync DB.":
                    return PosLocalization.T("supplierExcelImport.issueMissingBarcode");
                case "Barcode duplicato: viene usata l'ultima occorrenza.":
                    return PosLocalization.T("supplierExcelImport.issueDuplicateBarcode");
                case "Barcode duplicato nella revisione finale: viene usata l'ultima occorrenza.":
                    return PosLocalization.T("supplierExcelImport.issueDuplicateBarcodeFinal");
                case "Prezzo vendita vuoto: il prezzo vendita non verra sovrascritto senza conferma o compilazione.":
                    return PosLocalization.T("supplierExcelImport.issueRetailPriceEmpty");
                case "Nuovo prodotto senza productName, secondProductName o itemNumber: compila una delle colonne in Step 3 oppure seleziona Skip.":
                case "Nuovo prodotto senza productName, secondProductName o itemNumber.":
                    return PosLocalization.T("supplierExcelImport.issueNewIdentityMissing");
                case "Nuovo prodotto senza retailPrice.":
                    return PosLocalization.T("supplierExcelImport.issueNewRetailPriceMissing");
                case "retailPrice vuoto: il Sync DB mantiene il prezzo vendita esistente.":
                    return PosLocalization.T("supplierExcelImport.issueRetailPricePreserved");
            }

            if (source.StartsWith(InvalidNumberPrefix, StringComparison.Ordinal))
            {
                var field = source.Substring(InvalidNumberPrefix.Length).Trim().TrimEnd('.');
                return PosLocalization.F("supplierExcelImport.issueInvalidNumber", field);
            }

            return PosLocalization.T("supplierExcelImport.issueGeneric");
        }
    }

    public interface ISupplierExcelFileDialogService
    {
        string SelectSupplierExcelFile();
    }

    public interface ISupplierExcelCompletionDialogService
    {
        void ShowCompletion(string title, string message);
    }

    public sealed class SupplierExcelCompletionDialogService : ISupplierExcelCompletionDialogService
    {
        public void ShowCompletion(string title, string message)
        {
            ModernMessageDialog.Show(DialogOwnerHelper.GetSafeOwner(), title, message);
        }
    }

    public sealed class SupplierExcelViewModelSmokeResult
    {
        public string BackupPath { get; set; } = string.Empty;
        public long CatalogImportOutboxId { get; set; }
        public string CatalogImportOutboxStatus { get; set; } = string.Empty;
        public int Inserted { get; set; }
        public int NoChange { get; set; }
        public string SelectedFileName { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public int Updated { get; set; }
    }

    public sealed class SupplierExcelFileDialogService : ISupplierExcelFileDialogService
    {
        private readonly Func<Window> _ownerProvider;

        public SupplierExcelFileDialogService(Func<Window> ownerProvider = null)
        {
            _ownerProvider = ownerProvider;
        }

        public string SelectSupplierExcelFile()
        {
            var dlg = new OpenFileDialog
            {
                Title = PosLocalization.T("supplierExcelImport.filePickerTitle"),
                Filter = "Excel (*.xls;*.xlsx)|*.xls;*.xlsx",
                CheckFileExists = true,
                Multiselect = false
            };

            var owner = DialogOwnerHelper.GetSafeOwner(_ownerProvider == null ? null : _ownerProvider());
            if (owner == null)
                throw new InvalidOperationException(PosLocalization.T("supplierExcelImport.noActiveOwner"));

            owner.Activate();
            return dlg.ShowDialog(owner) == true ? dlg.FileName : null;
        }
    }
}

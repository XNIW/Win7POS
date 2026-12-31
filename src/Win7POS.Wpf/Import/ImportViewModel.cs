using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Win7POS.Core.Import;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Win7POS.Core;
using Win7POS.Data;
using Win7POS.Wpf.Infrastructure;
using Win7POS.Wpf.Localization;

namespace Win7POS.Wpf.Import
{
    public enum ImportKind { None, Csv, Xls, Xlsx }

    public sealed class ImportViewModel : INotifyPropertyChanged
    {
        private string _selectedPath;
        private string _summary;
        private string _status;
        private bool _isBusy;

        private bool _insertNew = true;
        private bool _updatePrice = true;
        private bool _updateName = false;
        private bool _dryRun = true;
        private string _lastAnalyzeFingerprint = string.Empty;
        private readonly FileLogger _logger = new FileLogger("ImportViewModel");

        // Preview items (kept as object to avoid hard coupling if core types change)
        public ObservableCollection<object> DiffItems { get; } = new ObservableCollection<object>();

        public string SelectedPath
        {
            get => _selectedPath ?? string.Empty;
            set
            {
                var next = value ?? string.Empty;
                if (IsApplying || string.Equals(_selectedPath ?? string.Empty, next, StringComparison.Ordinal))
                    return;
                _selectedPath = value ?? string.Empty;
                InvalidateAnalyzeResult(PosLocalization.T("import.analyzeFirst"));
                OnPropertyChanged();
                OnPropertyChanged(nameof(Kind));
                OnPropertyChanged(nameof(IsCsv));
                OnPropertyChanged(nameof(IsXlsx));
                OnPropertyChanged(nameof(IsXls));
                OnPropertyChanged(nameof(CanApplyImport));
                RaiseCanExecuteChanged();
            }
        }

        public ImportKind Kind
        {
            get
            {
                var p = (SelectedPath ?? "").Trim();
                var ext = Path.GetExtension(p).ToLowerInvariant();
                if (ext == ".csv") return ImportKind.Csv;
                if (ext == ".xls") return ImportKind.Xls;
                if (ext == ".xlsx") return ImportKind.Xlsx;
                return ImportKind.None;
            }
        }

        public bool IsCsv => Kind == ImportKind.Csv;
        public bool IsXlsx => Kind == ImportKind.Xlsx;
        public bool IsXls => Kind == ImportKind.Xls;

        public string Summary
        {
            get => _summary;
            set { _summary = value; OnPropertyChanged(); }
        }

        public string Status
        {
            get => _status;
            set { _status = value; OnPropertyChanged(); }
        }

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                _isBusy = value;
                OnPropertyChanged(nameof(IsApplying));
                OnPropertyChanged(nameof(CanChangeInput));
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanApplyImport));
                RaiseCanExecuteChanged();
            }
        }

        private CancellationTokenSource _analysis;
        private const int PageSize = 200;
        private int _offset;
        private bool _updateCost, _updateStock, _updateDetails;
        public bool IsApplying => IsBusy && _analysis == null;
        public bool CanChangeInput => !IsApplying;
        internal void CancelAnalysis() => _analysis?.Cancel();

        private void ChangeField(ref bool field, bool value, [CallerMemberName] string property = null)
        {
            if (field == value || IsApplying) return;
            field = value;
            InvalidateAnalyzeResult(PosLocalization.T("import.analyzeFirst"));
            OnPropertyChanged(property);
        }

        public bool InsertNew { get => _insertNew; set => ChangeField(ref _insertNew, value); }
        public bool UpdatePrice { get => _updatePrice; set => ChangeField(ref _updatePrice, value); }
        public bool UpdateName { get => _updateName; set => ChangeField(ref _updateName, value); }
        public bool UpdateCost { get => _updateCost; set => ChangeField(ref _updateCost, value); }
        public bool UpdateStock { get => _updateStock; set => ChangeField(ref _updateStock, value); }
        public bool UpdateDetails { get => _updateDetails; set => ChangeField(ref _updateDetails, value); }

        public bool DryRun
        {
            get => _dryRun;
            set
            {
                if (_dryRun == value || IsApplying) return;
                _dryRun = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ApplyModeText));
                RaiseCanExecuteChanged();
            }
        }

        public string DbPath => AppPaths.DbPath;

        public string ApplyModeText => PosLocalization.T(DryRun ? "import.modeDryRun" : "import.modeApply");
        public bool CanApplyImport => !IsBusy && _preview?.ErrorCount == 0 && HasCurrentAnalyzeResult();
        public ICommand NextPageCommand { get; }
        public ICommand PreviousPageCommand { get; }
        public string PageText => _preview == null ? "" : PosLocalization.F("import.page",
            DiffItems.Count == 0 ? 0 : _offset + 1, _offset + DiffItems.Count, _preview.PreviewCount,
            _preview.Total, _preview.DuplicateCount);

        private void ShowPage(int start)
        {
            _offset = start;
            DiffItems.Clear();
            if (_preview != null)
                foreach (var row in start == 0 ? _preview.Items : _preview.Page(start, PageSize)) DiffItems.Add(row);
            OnPropertyChanged(nameof(PageText));
            (PreviousPageCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (NextPageCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        public ICommand BrowseCommand { get; }
        public ICommand AnalyzeCommand { get; }
        public ICommand ApplyCommand { get; }

        private readonly ImportWorkflowService _service = new ImportWorkflowService();

        // Cache last analyze result for Apply (unico per CSV e XLSX)
        private ImportAnalyzeUiResult _preview;

        public ImportViewModel()
        {
            PreviousPageCommand = new RelayCommand(_ => ShowPage(_offset - PageSize), _ => _offset >= PageSize);
            NextPageCommand = new RelayCommand(_ => ShowPage(_offset + PageSize), _ => _offset + PageSize < (_preview?.PreviewCount ?? 0));
            BrowseCommand = new RelayCommand(_ => Browse(), _ => !IsBusy);
            AnalyzeCommand = new AsyncRelayCommand(AnalyzeAsync, _ => !IsBusy);
            ApplyCommand = new AsyncRelayCommand(ApplyAsync, _ => CanApplyImport);
            Summary = PosLocalization.T("import.initialSummary");
            Status = "";
        }

        private void Browse()
        {
            var dlg = new OpenFileDialog
            {
                Title = PosLocalization.T("import.selectFileTitle"),
                Filter = PosLocalization.T("import.dataFileFilter"),
                FilterIndex = 1,
                CheckFileExists = true,
                Multiselect = false
            };

            if (dlg.ShowDialog() == true)
            {
                SelectedPath = dlg.FileName;
                Status = "";
            }
        }

        private async Task AnalyzeAsync()
        {
            var path = (SelectedPath ?? "").Trim();
            if (path.Length == 0 || !File.Exists(path))
            {
                Status = PosLocalization.T("import.selectExistingFile");
                return;
            }

            if (IsBusy) return;
            var fingerprint = BuildCurrentAnalyzeFingerprint();
            _analysis = new CancellationTokenSource();
            IsBusy = true;
            Status = PosLocalization.T("import.analyzing");
            Summary = "";
            DiffItems.Clear();
            ClearAnalyzeCache();

            try
            {
                if (Kind != ImportKind.Csv && Kind != ImportKind.Xls && Kind != ImportKind.Xlsx)
                {
                    Status = PosLocalization.T("import.unsupportedExtension");
                    return;
                }

                var result = await _service.AnalyzeAsync(path, options: new ImportApplyOptions
                {
                    InsertNew = InsertNew, UpdateName = UpdateName, UpdatePrice = UpdatePrice,
                    UpdateCost = UpdateCost, UpdateStock = UpdateStock, UpdateDetails = UpdateDetails
                }, token: _analysis.Token).ConfigureAwait(true);
                _analysis.Token.ThrowIfCancellationRequested();
                if (fingerprint != BuildCurrentAnalyzeFingerprint())
                {
                    Status = PosLocalization.T("import.previewStale");
                    return;
                }
                _preview = result;
                _lastAnalyzeFingerprint = fingerprint;
                Summary = result.Summary;
                ShowPage(0);
                Status = PosLocalization.F(
                    "import.analysisSummary",
                    result.NewCount,
                    result.UpdateCount,
                    result.UnchangedCount,
                    result.ErrorCount);
                OnPropertyChanged(nameof(CanApplyImport));
                RaiseCanExecuteChanged();
            }
            catch (OperationCanceledException) { Status = PosLocalization.T("supplierExcelImport.statusAnalysisCancelled"); }
            catch (FormatException ex)
            {
                Status = PosLocalization.T("import.analysisFailedFriendly");
                var parts = ex.Message.Split('·');
                Summary = Status + Environment.NewLine + ex.Message;
                if (parts.Length == 4 && parts[2].Contains("Price"))
                    Summary += Environment.NewLine + ImportFeedback.Correct(parts[3].Trim());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Catalog import analysis failed");
                Status = PosLocalization.T("import.analysisFailedFriendly");
                Summary = Status;
            }
            finally
            {
                _analysis.Dispose();
                _analysis = null;
                IsBusy = false;
            }
        }

        private async Task ApplyAsync()
        {
            if (IsBusy)
            {
                Status = PosLocalization.T("import.operationInProgress");
                return;
            }

            if (Kind != ImportKind.Csv && Kind != ImportKind.Xls && Kind != ImportKind.Xlsx)
            {
                Status = PosLocalization.T("import.selectSupportedFile");
                return;
            }

            await ApplyUnifiedAsync().ConfigureAwait(true);
        }

        private async Task ApplyUnifiedAsync()
        {
            if (_preview == null || _preview.ErrorCount != 0)
            {
                Status = PosLocalization.T("import.analyzeFirst");
                return;
            }
            if (!HasCurrentAnalyzeResult())
            {
                InvalidateAnalyzeResult(PosLocalization.T("import.analyzeFirst"));
                Status = PosLocalization.T("import.analyzeFirst");
                return;
            }

            if (!DryRun)
            {
                if (!ApplyConfirmDialog.ShowConfirm(
                    Application.Current?.MainWindow,
                    PosLocalization.T("import.confirmApplyTitle"),
                    PosLocalization.T("import.confirmApplyMessage")))
                {
                    Status = PosLocalization.T("import.applyCancelled");
                    return;
                }
            }

            IsBusy = true;
            Status = PosLocalization.T(DryRun ? "import.applyDryRun" : "import.applyInProgress");

            try
            {
                var result = await _service.ApplyAsync(
                    _preview.RowsModel,
                    _preview.DiffModel,
                    InsertNew,
                    UpdatePrice,
                    UpdateName,
                    DryRun,
                    "",
                    updateCost: UpdateCost, updateStock: UpdateStock, updateDetails: UpdateDetails).ConfigureAwait(true);

                Summary = result.Summary;
                Status = result.Success
                    ? PosLocalization.T(DryRun ? "import.applyDryRunOk" : "import.applyOk")
                    : PosLocalization.T("import.applyCompletedWithErrors");
                if (result.Success && !DryRun)
                {
                    ClearAnalyzeCache();
                    Win7POS.Wpf.Infrastructure.CatalogEvents.AdvanceRevision();
                }
                OnPropertyChanged(nameof(CanApplyImport));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Catalog import apply failed");
                ClearAnalyzeCache();
                Status = GetSafeApplyFailure(ex);
                Summary = Status;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void RaiseCanExecuteChanged()
        {
            (BrowseCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (AnalyzeCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (ApplyCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }

        private static string GetSafeApplyFailure(Exception ex)
        {
            if (ex.InnerException is Microsoft.Data.Sqlite.SqliteException sql)
            {
                var context = (ex.Message ?? "").Split(':')[0];
                if (context.StartsWith("PriceHistory ", StringComparison.Ordinal) ||
                    context.StartsWith("Product row ", StringComparison.Ordinal))
                    return PosLocalization.F("import.rollback", context, sql.SqliteExtendedErrorCode);
            }
            if (ex.InnerException is InvalidOperationException reference &&
                (reference.Message.StartsWith("SupplierId /") || reference.Message.StartsWith("CategoryId /")))
                return PosLocalization.T("import.idConflict") + " " + reference.Message;
            if (ex.Message.StartsWith("Catalog ID ") || ex.Message.StartsWith("Dedicated local ") ||
                ex.Message.StartsWith("Conflicting ")) return PosLocalization.T("import.idConflict");
            var safeKeys = new[]
            {
                "import.backupNotCreated",
                "import.previewStale",
                "import.missingAnalyzedRows",
                "import.analyzeFirst",
                "import.applyRowErrors"
            };
            foreach (var key in safeKeys)
            {
                var safeMessage = PosLocalization.T(key);
                if (string.Equals(ex?.Message, safeMessage, StringComparison.Ordinal))
                {
                    return safeMessage;
                }
            }

            return PosLocalization.T("import.applyFailedFriendly");
        }

        private void InvalidateAnalyzeResult(string status)
        {
            CancelAnalysis();
            if (_preview == null && DiffItems.Count == 0)
                return;

            ClearAnalyzeCache();
            DiffItems.Clear();
            Status = status ?? string.Empty;
            Summary = PosLocalization.T("import.initialSummary");
            OnPropertyChanged(nameof(CanApplyImport));
            RaiseCanExecuteChanged();
        }

        private void ClearAnalyzeCache()
        {
            _preview = null;
            ShowPage(0);
            _lastAnalyzeFingerprint = string.Empty;
            OnPropertyChanged(nameof(CanApplyImport));
            RaiseCanExecuteChanged();
        }

        private bool HasCurrentAnalyzeResult()
        {
            if (_preview == null || string.IsNullOrWhiteSpace(_lastAnalyzeFingerprint))
                return false;
            return string.Equals(_lastAnalyzeFingerprint, BuildCurrentAnalyzeFingerprint(), StringComparison.Ordinal);
        }

        private string BuildCurrentAnalyzeFingerprint()
        {
            var path = (SelectedPath ?? string.Empty).Trim();
            var fullPath = string.Empty;
            long length = -1;
            long lastWriteTicks = -1;
            try
            {
                if (path.Length > 0 && File.Exists(path))
                {
                    var info = new FileInfo(path);
                    fullPath = info.FullName;
                    length = info.Length;
                    lastWriteTicks = info.LastWriteTimeUtc.Ticks;
                }
                else
                {
                    fullPath = Path.GetFullPath(path);
                }
            }
            catch
            {
                fullPath = path;
            }

            return string.Join("|", new[]
            {
                Kind.ToString(),
                fullPath,
                length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                lastWriteTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                InsertNew.ToString(),
                UpdatePrice.ToString(),
                UpdateName.ToString(), UpdateCost.ToString(), UpdateStock.ToString(), UpdateDetails.ToString()
            });
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        private sealed class RelayCommand : ICommand
        {
            private readonly Action<object> _execute;
            private readonly Func<object, bool> _canExecute;

            public RelayCommand(Action<object> execute, Func<object, bool> canExecute = null)
            {
                _execute = execute ?? throw new ArgumentNullException(nameof(execute));
                _canExecute = canExecute;
            }

            public bool CanExecute(object parameter) => _canExecute == null || _canExecute(parameter);
            public void Execute(object parameter) => _execute(parameter);

            public event EventHandler CanExecuteChanged;
            public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }

        private sealed class AsyncRelayCommand : ICommand
        {
            private readonly Func<Task> _executeAsync;
            private readonly Func<object, bool> _canExecute;

            public AsyncRelayCommand(Func<Task> executeAsync, Func<object, bool> canExecute = null)
            {
                _executeAsync = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));
                _canExecute = canExecute;
            }

            public bool CanExecute(object parameter) => _canExecute == null || _canExecute(parameter);

            public async void Execute(object parameter)
            {
                try
                {
                    await _executeAsync().ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    Win7POS.Wpf.Infrastructure.UiErrorHandler.Handle(ex, null, "Import AsyncRelayCommand failed");
                }
            }

            public event EventHandler CanExecuteChanged;
            public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

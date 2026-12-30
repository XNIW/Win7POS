using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Win7POS.Core.Models;
using Win7POS.Core.Security;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Import;
using Win7POS.Wpf.Infrastructure;
using Win7POS.Wpf.Infrastructure.Security;
using Win7POS.Wpf.Localization;
using Win7POS.Wpf.Products.Images;

namespace Win7POS.Wpf.Products
{
    public sealed class ProductsViewModel : INotifyPropertyChanged, IDisposable
    {
        private readonly ProductsWorkflowService _service;
        private readonly FileLogger _logger = new FileLogger("ProductsViewModel");
        private readonly IPermissionService _permissionService;

        private string _searchText = string.Empty;
        private string _statusMessage = PosLocalization.T("products.ready");
        private bool _isBusy;
        private ProductDetailsRow _selectedProduct;
        private CategoryListItem _selectedCategory;
        private SupplierListItem _selectedSupplier;
        private bool _suppressFilterDirty;
        private bool _suppressSelectorText;
        private bool _areFiltersDirty;
        private bool _loaded;
        private bool _disposed;
        private readonly Func<bool> _isCurrentSession;
        internal bool IsCurrent => !_disposed && (_isCurrentSession?.Invoke() ?? true);
        private long _pageRevision = -1;
        private Task _loadTask = Task.CompletedTask;
        private Task _pageTask = Task.CompletedTask;
        private Task _pendingStats = Task.CompletedTask;
        private CancellationTokenSource _statsRequest;
        private bool _statsAvailable;
        internal Task CatalogStatsTask { get; private set; } = Task.CompletedTask;
        private string _appliedSearchText = string.Empty;
        private int? _appliedCategoryId;
        private int? _appliedSupplierId;
        private string _categoryFilterText = string.Empty;
        private string _supplierFilterText = string.Empty;
        private bool _isCategoryDropdownOpen;
        private bool _isSupplierDropdownOpen;
        private int _pageIndex = 1;
        private int _totalCount;
        private const int PageSize = 200;

        private readonly ProductRows _rows = new ProductRows();
        public ObservableCollection<ProductDetailsRow> Items => _rows;
        public ObservableCollection<CategoryListItem> Categories { get; } = new ObservableCollection<CategoryListItem>();
        public ObservableCollection<SupplierListItem> Suppliers { get; } = new ObservableCollection<SupplierListItem>();
        public ObservableCollection<CategoryListItem> FilteredCategories { get; } = new ObservableCollection<CategoryListItem>();
        public ObservableCollection<SupplierListItem> FilteredSuppliers { get; } = new ObservableCollection<SupplierListItem>();
        public ObservableCollection<ProductCatalogStatChip> CatalogStatsChips { get; } = new ObservableCollection<ProductCatalogStatChip>();

        public bool ProductImagesPhaseAEnabled =>
            ProductImageFeatureFlags.IsPhaseAEnabled;

        public int PageSizeValue => PageSize;
        public int PageIndex { get => _pageIndex; set { var v = value < 1 ? 1 : value; if (_pageIndex == v) return; _pageIndex = v; OnPropertyChanged(); RaiseCanExecuteChanged(); } }
        public int TotalCount { get => _totalCount; private set { _totalCount = value; OnPropertyChanged(); OnPropertyChanged(nameof(TotalPages)); OnPropertyChanged(nameof(PagingStatus)); OnPropertyChanged(nameof(ResultSummary)); RaiseCanExecuteChanged(); } }
        public int TotalPages => Math.Max(1, (TotalCount + PageSize - 1) / PageSize);
        public string PagingStatus => PosLocalization.F(
            "products.pageStatus",
            Items.Count,
            TotalCount,
            PageIndex,
            TotalPages);
        public string ResultSummary => PagingStatus;
        public bool IsEmpty => !IsBusy && Items.Count == 0;
        private bool HasAppliedFilters =>
            !string.IsNullOrWhiteSpace(_appliedSearchText) ||
            _appliedCategoryId.HasValue ||
            _appliedSupplierId.HasValue;
        public string EmptyStateTitle => PosLocalization.T(
            HasAppliedFilters ? "products.emptyFiltered" : "products.emptyCatalog");
        public string EmptyStateHelp => PosLocalization.T(
            HasAppliedFilters ? "products.emptyFilteredHelp" : "products.emptyCatalogHelp");

        private string _goPageText = "";
        public string GoPageText { get => _goPageText; set { _goPageText = value ?? ""; OnPropertyChanged(); } }

        public string SearchText
        {
            get => _searchText;
            set
            {
                var next = value ?? string.Empty;
                if (string.Equals(_searchText, next, StringComparison.Ordinal))
                    return;
                _searchText = next;
                OnPropertyChanged();
                MarkFiltersDirty();
            }
        }

        public string StatusMessage
        {
            get => _statusMessage;
            set { _statusMessage = value ?? string.Empty; OnPropertyChanged(); }
        }

        public bool IsBusy
        {
            get => _isBusy;
            set { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsEmpty)); RaiseCanExecuteChanged(); }
        }

        public ProductDetailsRow SelectedProduct
        {
            get => _selectedProduct;
            set { _selectedProduct = value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
        }

        public CategoryListItem SelectedCategory
        {
            get => _selectedCategory;
            set
            {
                if (_selectedCategory == value) return;
                _selectedCategory = value;
                OnPropertyChanged();
                if (!_suppressSelectorText)
                    SetCategoryFilterTextFromSelection(value);
                MarkFiltersDirty();
            }
        }

        public SupplierListItem SelectedSupplier
        {
            get => _selectedSupplier;
            set
            {
                if (_selectedSupplier == value) return;
                _selectedSupplier = value;
                OnPropertyChanged();
                if (!_suppressSelectorText)
                    SetSupplierFilterTextFromSelection(value);
                MarkFiltersDirty();
            }
        }

        public string SupplierFilterText
        {
            get => _supplierFilterText;
            set
            {
                var next = value ?? string.Empty;
                if (string.Equals(_supplierFilterText, next, StringComparison.Ordinal))
                    return;

                _supplierFilterText = next;
                OnPropertyChanged();
                RefreshFilteredSuppliers();
                if (!_suppressSelectorText)
                {
                    SyncSupplierSelectionFromText(next);
                    IsSupplierDropdownOpen = !string.IsNullOrWhiteSpace(next) && FilteredSuppliers.Count > 0;
                    MarkFiltersDirty();
                }
            }
        }

        public string CategoryFilterText
        {
            get => _categoryFilterText;
            set
            {
                var next = value ?? string.Empty;
                if (string.Equals(_categoryFilterText, next, StringComparison.Ordinal))
                    return;

                _categoryFilterText = next;
                OnPropertyChanged();
                RefreshFilteredCategories();
                if (!_suppressSelectorText)
                {
                    SyncCategorySelectionFromText(next);
                    IsCategoryDropdownOpen = !string.IsNullOrWhiteSpace(next) && FilteredCategories.Count > 0;
                    MarkFiltersDirty();
                }
            }
        }

        public bool IsSupplierDropdownOpen
        {
            get => _isSupplierDropdownOpen;
            set
            {
                if (_isSupplierDropdownOpen == value) return;
                _isSupplierDropdownOpen = value;
                OnPropertyChanged();
            }
        }

        public bool IsCategoryDropdownOpen
        {
            get => _isCategoryDropdownOpen;
            set
            {
                if (_isCategoryDropdownOpen == value) return;
                _isCategoryDropdownOpen = value;
                OnPropertyChanged();
            }
        }

        public bool HasActiveFilters =>
            AreFiltersDirty ||
            !string.IsNullOrWhiteSpace(_appliedSearchText) ||
            _appliedCategoryId.HasValue ||
            _appliedSupplierId.HasValue;

        public bool AreFiltersDirty
        {
            get => _areFiltersDirty;
            private set
            {
                if (_areFiltersDirty == value) return;
                _areFiltersDirty = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasActiveFilters));
                OnPropertyChanged(nameof(FilterSummary));
                RaiseCanExecuteChanged();
            }
        }

        public string FilterSummary
        {
            get
            {
                var parts = new System.Collections.Generic.List<string>();
                var categoryId = GetPendingCategoryId();
                var supplierId = GetPendingSupplierId();
                if (categoryId.HasValue)
                    parts.Add(PosLocalization.F("products.filterCategory", SelectedCategory?.Name ?? ""));
                if (supplierId.HasValue)
                    parts.Add(PosLocalization.F("products.filterSupplier", SelectedSupplier?.Name ?? ""));
                if (!string.IsNullOrWhiteSpace(SearchText))
                    parts.Add(PosLocalization.F("products.filterText", SearchText.Trim()));

                if (parts.Count == 0)
                    return AreFiltersDirty
                        ? PosLocalization.F("products.filtersDirty", PosLocalization.T("products.noFilters"))
                        : PosLocalization.T("products.noFilters");

                var summary = string.Join(" | ", parts);
                return AreFiltersDirty
                    ? PosLocalization.F("products.filtersDirty", summary)
                    : PosLocalization.F("products.filtersSummary", summary);
            }
        }

        public ICommand SearchCommand { get; }
        public ICommand ApplyFiltersCommand { get; }
        public ICommand RefreshCommand { get; }
        public ICommand NewProductCommand { get; }
        public ICommand EditProductCommand { get; }
        public ICommand CopyNewCommand { get; }
        public ICommand DeleteCommand { get; }
        public ICommand ImportCommand { get; }
        public ICommand SupplierExcelImportCommand { get; }
        public ICommand ExportDataCommand { get; }
        public ICommand OpenPriceHistoryCommand { get; }
        public ICommand PrevPageCommand { get; }
        public ICommand NextPageCommand { get; }
        public ICommand GoToPageCommand { get; }
        public ICommand ClearFiltersCommand { get; }

        public ProductsViewModel(IPermissionService permissionService = null, ProductsWorkflowService service = null)
            : this(permissionService, service, null) { }

        internal ProductsViewModel(IPermissionService permissionService, ProductsWorkflowService service, Func<bool> isCurrentSession)
        {
            _isCurrentSession = isCurrentSession;
            _service = service ?? ProductsWorkflowService.CreateDefault();
            _permissionService = permissionService ?? CreatePermissionService();
            ApplyFiltersCommand = new AsyncRelayCommand(ApplyFiltersAsync, _ => !IsBusy, _logger);
            SearchCommand = ApplyFiltersCommand;
            RefreshCommand = new AsyncRelayCommand(RefreshAsync, _ => !IsBusy, _logger);
            NewProductCommand = new AsyncRelayCommand(NewProductAsync, _ => CanEditCatalog, _logger);
            EditProductCommand = new AsyncRelayCommand(EditProductAsync, _ => CanEditSelectedProduct, _logger);
            CopyNewCommand = new AsyncRelayCommand(CopyNewAsync, _ => CanEditSelectedProduct, _logger);
            DeleteCommand = new AsyncRelayCommand(DeleteAsync, _ => CanEditSelectedProduct, _logger);
            ImportCommand = new AsyncRelayCommand(ImportAsync, _ => CanImportCatalog, _logger);
            SupplierExcelImportCommand = new AsyncRelayCommand(SupplierExcelImportAsync, _ => CanImportCatalog, _logger);
            ExportDataCommand = new AsyncRelayCommand(ExportDataAsync, _ => !IsBusy, _logger);
            OpenPriceHistoryCommand = new AsyncRelayCommand(OpenPriceHistoryAsync, _ => !IsBusy && SelectedProduct != null, _logger);
            PrevPageCommand = new AsyncRelayCommand(PrevPageAsync, _ => !IsBusy && PageIndex > 1, _logger);
            NextPageCommand = new AsyncRelayCommand(NextPageAsync, _ => !IsBusy && PageIndex < TotalPages, _logger);
            GoToPageCommand = new AsyncRelayCommand(GoToPageAsync, _ => !IsBusy, _logger);
            ClearFiltersCommand = new AsyncRelayCommand(ClearFiltersAsync, _ => !IsBusy && HasActiveFilters, _logger);
        }

        public Task LoadAsync()
        {
            if (!IsCurrent) return Task.CompletedTask;
            if (!_loadTask.IsCompleted) return _loadTask;
            if (IsBusy) return Task.CompletedTask;
            if (_loaded && _pageRevision == CatalogEvents.Revision)
            {
                if (!_statsAvailable && _statsRequest == null) StartCatalogStats();
                return Task.CompletedTask;
            }
            return _loadTask = ReloadAsync(applyFilters: !_loaded);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _statsRequest?.Cancel();
        }

        internal async Task StopAsync()
        {
            Dispose();
            try { await Task.WhenAll(_loadTask, _pageTask, _pendingStats).ConfigureAwait(true); }
            catch (Exception ex) { _logger.LogWarning("Products read stopped.", ex); }
        }

        private static IPermissionService CreatePermissionService()
        {
            var session = OperatorSessionHolder.Current;
            return session == null ? null : new PermissionService(session);
        }

        private bool HasPermission(string permissionCode)
        {
            return _permissionService?.Has(permissionCode) == true;
        }

        private bool CanEditCatalog => !IsBusy && HasPermission(PermissionCodes.CatalogEdit);
        private bool CanEditSelectedProduct => CanEditCatalog && SelectedProduct != null;
        private bool CanImportCatalog => !IsBusy && HasPermission(PermissionCodes.CatalogImport);
        private bool CanEditPrices => !IsBusy && HasPermission(PermissionCodes.CatalogPriceEdit);

        private bool DemandProductPermission(string permissionCode, string operationKey)
        {
            if (HasPermission(permissionCode))
                return true;

            StatusMessage = PosLocalization.F("products.permissionDenied", PosLocalization.T(operationKey));
            return false;
        }

        private Task RefreshAsync()
        {
            if (!IsCurrent || IsBusy) return Task.CompletedTask;
            return _loadTask = ReloadAsync(applyFilters: false);
        }

        private async Task ReloadAsync(bool applyFilters)
        {
            IsBusy = true;
            try
            {
                _pageRevision = -1;
                _statsRequest?.Cancel();
                SetCatalogStats(null);
                await LoadCategoriesAsync().ConfigureAwait(true);
                if (!IsCurrent) return;
                await LoadSuppliersAsync().ConfigureAwait(true);
                if (!IsCurrent) return;
                if (applyFilters)
                    await ApplyFiltersAsync().ConfigureAwait(true);
                else
                {
                    _service.ResetProductPaging();
                    await LoadPageAsync(1).ConfigureAwait(true);
                }
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task LoadCategoriesAsync()
        {
            var currentId = SelectedCategory?.Id ?? 0;
            var raw = await _service.GetCategoriesAsync().ConfigureAwait(true);
            if (!IsCurrent) return;
            Categories.Clear();
            Categories.Add(new CategoryListItem { Id = 0, Name = PosLocalization.T("products.allCategories") });
            foreach (var c in (raw ?? Enumerable.Empty<CategoryListItem>())
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Name))
                .GroupBy(x => x.Id)
                .Select(g => g.First())
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                Categories.Add(c);
            _suppressFilterDirty = true;
            try
            {
                SelectedCategory = Categories.FirstOrDefault(c => c.Id == currentId) ?? Categories.FirstOrDefault();
                SetCategoryFilterTextFromSelection(SelectedCategory);
                RefreshFilteredCategories();
            }
            finally
            {
                _suppressFilterDirty = false;
            }
        }

        private void StartCatalogStats()
        {
            _statsRequest = new CancellationTokenSource();
            CatalogStatsTask = RefreshCatalogStatsAsync(_pageRevision, _statsRequest);
            _pendingStats = _pendingStats.IsCompleted ? CatalogStatsTask : Task.WhenAll(_pendingStats, CatalogStatsTask);
        }

        private async Task RefreshCatalogStatsAsync(long revision, CancellationTokenSource request)
        {
            try
            {
                var stats = await _service.GetCatalogStatsAsync(request.Token).ConfigureAwait(true);
                if (IsCurrent && !request.IsCancellationRequested && revision == CatalogEvents.Revision)
                    SetCatalogStats(stats);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // The four unavailable placeholders remain visible on failure.
                if (!request.IsCancellationRequested) _logger.LogWarning("Catalog stats refresh failed.", ex);
            }
            finally
            {
                if (ReferenceEquals(_statsRequest, request)) _statsRequest = null;
                request.Dispose();
            }
        }

        private void SetCatalogStats(ProductCatalogStats stats)
        {
            _statsAvailable = stats != null;
            CatalogStatsChips.Clear();
            AddStatChip("products.stats.products", stats?.TotalProducts);
            AddStatChip("products.stats.categories", stats?.TotalCategories);
            AddStatChip("products.stats.suppliers", stats?.TotalSuppliers);
            AddStatChip("products.stats.stockUnits", stats?.TotalStockUnits, "#,0.############################");
        }

        private void AddStatChip(string labelKey, decimal? value, string format = "N0")
        {
            CatalogStatsChips.Add(new ProductCatalogStatChip
            {
                Label = PosLocalization.T(labelKey),
                Value = value.HasValue
                    ? value.Value.ToString(format, CultureInfo.CurrentCulture)
                    : PosLocalization.T("common.unavailableShort")
            });
        }

        private async Task LoadSuppliersAsync()
        {
            var currentId = SelectedSupplier?.Id ?? 0;
            var raw = await _service.GetSuppliersAsync().ConfigureAwait(true);
            if (!IsCurrent) return;
            Suppliers.Clear();
            Suppliers.Add(new SupplierListItem { Id = 0, Name = PosLocalization.T("products.allSuppliers") });
            foreach (var s in (raw ?? Enumerable.Empty<SupplierListItem>())
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Name))
                .GroupBy(x => x.Id)
                .Select(g => g.First())
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                Suppliers.Add(s);
            _suppressFilterDirty = true;
            try
            {
                SelectedSupplier = Suppliers.FirstOrDefault(s => s.Id == currentId) ?? Suppliers.FirstOrDefault();
                SetSupplierFilterTextFromSelection(SelectedSupplier);
                RefreshFilteredSuppliers();
            }
            finally
            {
                _suppressFilterDirty = false;
            }
        }

        private async Task ClearFiltersAsync()
        {
            _suppressFilterDirty = true;
            try
            {
                SelectedCategory = Categories.FirstOrDefault();
                SelectedSupplier = Suppliers.FirstOrDefault();
                SearchText = string.Empty;
                SupplierFilterText = string.Empty;
                CategoryFilterText = string.Empty;
                RefreshFilteredSuppliers();
                RefreshFilteredCategories();
                IsSupplierDropdownOpen = false;
                IsCategoryDropdownOpen = false;
                _appliedSearchText = string.Empty;
                _appliedCategoryId = null;
                _appliedSupplierId = null;
                AreFiltersDirty = false;
            }
            finally
            {
                _suppressFilterDirty = false;
            }

            OnPropertyChanged(nameof(HasActiveFilters));
            OnPropertyChanged(nameof(FilterSummary));
            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateHelp));
            RaiseCanExecuteChanged();
            _service.ResetProductPaging();
            await LoadPageAsync(1).ConfigureAwait(true);
        }

        private int? GetPendingCategoryId()
        {
            if (SelectedCategory == null || SelectedCategory.Id == 0) return null;
            return SelectedCategory.Id;
        }

        private int? GetPendingSupplierId()
        {
            if (SelectedSupplier == null || SelectedSupplier.Id == 0) return null;
            return SelectedSupplier.Id;
        }

        private void MarkFiltersDirty()
        {
            if (_suppressFilterDirty)
                return;

            var pendingSupplierId = GetPendingSupplierId();
            var pendingCategoryId = GetPendingCategoryId();
            var unresolvedSupplierText = !pendingSupplierId.HasValue &&
                !string.IsNullOrWhiteSpace(SupplierFilterText) &&
                FindExactSupplier(SupplierFilterText) == null;
            var unresolvedCategoryText = !pendingCategoryId.HasValue &&
                !string.IsNullOrWhiteSpace(CategoryFilterText) &&
                FindExactCategory(CategoryFilterText) == null;
            AreFiltersDirty = !string.Equals(
                                  (SearchText ?? string.Empty).Trim(),
                                  (_appliedSearchText ?? string.Empty).Trim(),
                                  StringComparison.OrdinalIgnoreCase) ||
                              pendingSupplierId != _appliedSupplierId ||
                              pendingCategoryId != _appliedCategoryId ||
                              unresolvedSupplierText ||
                              unresolvedCategoryText;
            OnPropertyChanged(nameof(HasActiveFilters));
            OnPropertyChanged(nameof(FilterSummary));
            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateHelp));
            RaiseCanExecuteChanged();
        }

        private async Task ApplyFiltersAsync()
        {
            ResolveTypedFilterSelections();
            _appliedSearchText = (SearchText ?? string.Empty).Trim();
            _appliedCategoryId = GetPendingCategoryId();
            _appliedSupplierId = GetPendingSupplierId();
            AreFiltersDirty = false;
            IsSupplierDropdownOpen = false;
            IsCategoryDropdownOpen = false;
            SelectedProduct = null;
            _service.ResetProductPaging();
            await LoadPageAsync(1).ConfigureAwait(true);
            OnPropertyChanged(nameof(HasActiveFilters));
            OnPropertyChanged(nameof(FilterSummary));
            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateHelp));
        }

        private void SetSupplierFilterTextFromSelection(SupplierListItem value)
        {
            _suppressSelectorText = true;
            try
            {
                SupplierFilterText = value == null || value.Id == 0 ? string.Empty : value.Name ?? string.Empty;
            }
            finally
            {
                _suppressSelectorText = false;
            }
        }

        private void SetCategoryFilterTextFromSelection(CategoryListItem value)
        {
            _suppressSelectorText = true;
            try
            {
                CategoryFilterText = value == null || value.Id == 0 ? string.Empty : value.Name ?? string.Empty;
            }
            finally
            {
                _suppressSelectorText = false;
            }
        }

        private void SyncSupplierSelectionFromText(string text)
        {
            var match = FindExactSupplier(text);
            if (match != null)
            {
                SelectedSupplier = match;
                return;
            }

            if (string.IsNullOrWhiteSpace(text))
                SelectedSupplier = Suppliers.FirstOrDefault();
            else if (SelectedSupplier != null && !string.Equals(SelectedSupplier.Name ?? string.Empty, text, StringComparison.OrdinalIgnoreCase))
            {
                _suppressSelectorText = true;
                try
                {
                    SelectedSupplier = null;
                }
                finally
                {
                    _suppressSelectorText = false;
                }
            }
        }

        private void SyncCategorySelectionFromText(string text)
        {
            var match = FindExactCategory(text);
            if (match != null)
            {
                SelectedCategory = match;
                return;
            }

            if (string.IsNullOrWhiteSpace(text))
                SelectedCategory = Categories.FirstOrDefault();
            else if (SelectedCategory != null && !string.Equals(SelectedCategory.Name ?? string.Empty, text, StringComparison.OrdinalIgnoreCase))
            {
                _suppressSelectorText = true;
                try
                {
                    SelectedCategory = null;
                }
                finally
                {
                    _suppressSelectorText = false;
                }
            }
        }

        private void ResolveTypedFilterSelections()
        {
            var supplier = FindExactSupplier(SupplierFilterText) ?? (FilteredSuppliers.Count == 1 ? FilteredSuppliers[0] : null);
            if (supplier != null)
                SelectedSupplier = supplier;

            var category = FindExactCategory(CategoryFilterText) ?? (FilteredCategories.Count == 1 ? FilteredCategories[0] : null);
            if (category != null)
                SelectedCategory = category;
        }

        private SupplierListItem FindExactSupplier(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return Suppliers.FirstOrDefault();

            var trimmed = text.Trim();
            return Suppliers.FirstOrDefault(x => string.Equals(x.Name ?? string.Empty, trimmed, StringComparison.OrdinalIgnoreCase));
        }

        private CategoryListItem FindExactCategory(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return Categories.FirstOrDefault();

            var trimmed = text.Trim();
            return Categories.FirstOrDefault(x => string.Equals(x.Name ?? string.Empty, trimmed, StringComparison.OrdinalIgnoreCase));
        }

        private void RefreshFilteredSuppliers()
        {
            var text = SupplierFilterText?.Trim() ?? string.Empty;
            FilteredSuppliers.Clear();
            foreach (var supplier in Suppliers.Where(x => MatchesFilterText(x?.Name, text)))
                FilteredSuppliers.Add(supplier);
        }

        private void RefreshFilteredCategories()
        {
            var text = CategoryFilterText?.Trim() ?? string.Empty;
            FilteredCategories.Clear();
            foreach (var category in Categories.Where(x => MatchesFilterText(x?.Name, text)))
                FilteredCategories.Add(category);
        }

        private static bool MatchesFilterText(string name, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return true;

            return (name ?? string.Empty).IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private Task LoadPageAsync(int targetPage) => _pageTask = LoadPageCoreAsync(targetPage);

        private async Task LoadPageCoreAsync(int targetPage)
        {
            if (!IsCurrent) return;
            var wasBusy = IsBusy;
            if (!wasBusy) IsBusy = true;
            try
            {
                var categoryId = _appliedCategoryId;
                var supplierId = _appliedSupplierId;
                var selectedId = SelectedProduct?.Id;
                var page = await _service.LoadDetailsPageAsync(
                    _appliedSearchText,
                    targetPage,
                    PageSize,
                    categoryId,
                    supplierId).ConfigureAwait(true);

                if (!IsCurrent) return;
                if (page.CatalogRevision != CatalogEvents.Revision)
                    throw new InvalidOperationException("Catalog changed before publishing the product page.");

                _rows.Replace(page.Items);
                if (_pageRevision != page.CatalogRevision)
                {
                    _statsRequest?.Cancel();
                    if (_pageRevision >= 0) SetCatalogStats(null);
                    _pageRevision = page.CatalogRevision;
                    StartCatalogStats();
                }
                _loaded = true;
                TotalCount = page.TotalCount;
                PageIndex = page.PageIndex;
                SelectedProduct = selectedId.HasValue
                    ? Items.FirstOrDefault(item => item.Id == selectedId.Value)
                    : null;
                StatusMessage = PosLocalization.T("products.ready");
                OnPropertyChanged(nameof(PagingStatus));
                OnPropertyChanged(nameof(ResultSummary));
                OnPropertyChanged(nameof(IsEmpty));
                RaiseCanExecuteChanged();
            }
            catch (Exception ex)
            {
                StatusMessage = PosLocalization.F("products.searchError", SafeOperatorError());
                _logger.LogError(ex, "Products search failed");
            }
            finally
            {
                if (!wasBusy) IsBusy = false;
            }
        }

        private async Task PrevPageAsync()
        {
            if (PageIndex <= 1) return;
            await LoadPageAsync(PageIndex - 1).ConfigureAwait(false);
        }

        private async Task NextPageAsync()
        {
            if (PageIndex >= TotalPages) return;
            await LoadPageAsync(PageIndex + 1).ConfigureAwait(false);
        }

        private async Task GoToPageAsync()
        {
            if (string.IsNullOrWhiteSpace(GoPageText) ||
                !int.TryParse(GoPageText.Trim(), out var page) ||
                page < 1 ||
                page > TotalPages)
            {
                return;
            }

            await LoadPageAsync(page).ConfigureAwait(false);
        }

        private async Task NewProductAsync()
        {
            if (!DemandProductPermission(PermissionCodes.CatalogEdit, "products.operationEditCatalog")) return;
            try
            {
                var ok = await ProductEditDialog.ShowAsync(ProductEditMode.New, null, _service).ConfigureAwait(true);
                if (ok) await RefreshAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Products NewProduct dialog");
                StatusMessage = PosLocalization.F("products.dialogOpenError", SafeOperatorError());
            }
        }

        private async Task EditProductAsync()
        {
            if (SelectedProduct == null) return;
            if (!DemandProductPermission(PermissionCodes.CatalogEdit, "products.operationEditCatalog")) return;
            try
            {
                var full = await _service.GetDetailsByIdAsync(SelectedProduct.Id).ConfigureAwait(true);
                if (full == null)
                {
                    StatusMessage = PosLocalization.T("products.notFound");
                    return;
                }
                var ok = await ProductEditDialog.ShowAsync(ProductEditMode.Edit, full, _service).ConfigureAwait(true);
                if (ok) await RefreshAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Products EditProduct dialog");
                StatusMessage = PosLocalization.F("products.dialogOpenError", SafeOperatorError());
            }
        }

        private async Task CopyNewAsync()
        {
            if (SelectedProduct == null) return;
            if (!DemandProductPermission(PermissionCodes.CatalogEdit, "products.operationEditCatalog")) return;
            try
            {
                var full = await _service.GetDetailsByIdAsync(SelectedProduct.Id).ConfigureAwait(true);
                if (full == null)
                {
                    StatusMessage = PosLocalization.T("products.notFound");
                    return;
                }
                var ok = await ProductEditDialog.ShowAsync(ProductEditMode.Duplicate, full, _service).ConfigureAwait(true);
                if (ok) await RefreshAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                StatusMessage = SafeOperatorError();
                _logger.LogError(ex, "Products Duplicate failed");
            }
        }

        private async Task DeleteAsync()
        {
            if (SelectedProduct == null) return;
            if (!DemandProductPermission(PermissionCodes.CatalogEdit, "products.operationEditCatalog")) return;

            var okToDelete = DeleteProductConfirmDialog.ShowDialog(
                DialogOwnerHelper.GetSafeOwner(),
                SelectedProduct.Barcode,
                SelectedProduct.Name);

            if (!okToDelete)
                return;

            try
            {
                var ok = await _service.DeleteProductAsync(SelectedProduct.Barcode).ConfigureAwait(true);
                StatusMessage = ok
                    ? PosLocalization.T("products.deleted")
                    : PosLocalization.T("products.deleteFailed");
                if (ok)
                    await RefreshAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Products Delete failed");
                StatusMessage = PosLocalization.F("products.deleteError", SafeOperatorError());
            }
        }

        private async Task ImportAsync()
        {
            if (!DemandProductPermission(PermissionCodes.CatalogImport, "products.operationImportCatalog")) return;
            try
            {
                ImportDataDialog.ShowDialog(DialogOwnerHelper.GetSafeOwner());
                StatusMessage = PosLocalization.T("products.catalogUpdating");
                await RefreshAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                StatusMessage = SafeOperatorError();
                _logger.LogError(ex, "Products Import failed");
            }
        }

        private async Task SupplierExcelImportAsync()
        {
            if (!DemandProductPermission(PermissionCodes.CatalogImport, "products.operationImportCatalog")) return;
            try
            {
                var applied = SupplierExcelImportDialog.ShowDialog(
                    DialogOwnerHelper.GetSafeOwner(),
                    () => DemandProductPermission(
                        PermissionCodes.CatalogImport,
                        "products.operationImportCatalog"));
                if (applied)
                {
                    CatalogEvents.RaiseCatalogChanged(null);
                    StatusMessage = PosLocalization.T("products.catalogUpdating");
                    await RefreshAsync().ConfigureAwait(true);
                }
                else
                {
                    StatusMessage = PosLocalization.T("products.ready");
                }
            }
            catch (Exception ex)
            {
                StatusMessage = SafeOperatorError();
                _logger.LogError(ex, "Products Supplier Excel import failed");
            }
        }

        private async Task ExportDataAsync()
        {
            IsBusy = true;
            try
            {
                StatusMessage = PosLocalization.T("products.exportOpening");
                var choice = ExportDataDialog.ShowDialogAndGetChoice(DialogOwnerHelper.GetSafeOwner());
                if (choice == null)
                {
                    StatusMessage = PosLocalization.T("products.exportCancelled");
                    return;
                }

                var path = choice.TargetPath;
                StatusMessage = PosLocalization.T("products.exportInProgress");
                if (choice.Format == ExportDataFormat.Xlsx)
                {
                    await _service.ExportWorkbookAsync(path).ConfigureAwait(true);
                    StatusMessage = PosLocalization.F("products.exportXlsxDone", path);
                }
                else
                {
                    await _service.ExportSingleCsvAsync(path).ConfigureAwait(true);
                    StatusMessage = PosLocalization.F("products.exportCsvDone", path);
                }
            }
            catch (IOException ioEx)
            {
                StatusMessage = PosLocalization.T("products.exportFileBusy");
                _logger.LogError(ioEx, "Products export I/O error");
            }
            catch (UnauthorizedAccessException uaEx)
            {
                StatusMessage = PosLocalization.T("products.exportPermissionDenied");
                _logger.LogError(uaEx, "Products export permission error");
            }
            catch (Exception ex)
            {
                StatusMessage = PosLocalization.F("products.exportDataError", SafeOperatorError());
                _logger.LogError(ex, "Products export data failed");
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task OpenPriceHistoryAsync()
        {
            if (SelectedProduct == null) return;
            try
            {
                var full = await _service.GetDetailsByIdAsync(SelectedProduct.Id).ConfigureAwait(true);
                if (full == null)
                {
                    StatusMessage = PosLocalization.T("products.notFound");
                    return;
                }
                ProductPriceHistoryDialog.ShowDialog(DialogOwnerHelper.GetSafeOwner(), full.Id, full.Barcode ?? "", full.Name ?? "", full.UnitPrice, full.PurchasePrice, CanEditPrices);
            }
            catch (Exception ex)
            {
                StatusMessage = PosLocalization.F("products.priceHistoryOpenError", SafeOperatorError());
                _logger.LogError(ex, "Open price history failed");
            }
        }

        private void RaiseCanExecuteChanged()
        {
            (SearchCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (ApplyFiltersCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (RefreshCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (NewProductCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (EditProductCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (CopyNewCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (DeleteCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (ImportCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (SupplierExcelImportCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (ExportDataCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (OpenPriceHistoryCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (PrevPageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (NextPageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (GoToPageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (ClearFiltersCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }

        private static string SafeOperatorError()
        {
            return PosLocalization.T("app.genericErrorCheckLog");
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        private sealed class ProductRows : ObservableCollection<ProductDetailsRow>
        {
            // Keep the bound collection and its view, but notify the grid only once per page.
            public void Replace(System.Collections.Generic.IReadOnlyList<ProductDetailsRow> page)
            {
                CheckReentrancy();
                Items.Clear();
                foreach (var row in page) Items.Add(row);
                OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
                OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
                OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
                    System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
            }
        }

        public sealed class ProductCatalogStatChip
        {
            public string Label { get; set; }
            public string Value { get; set; }
        }

        private sealed class AsyncRelayCommand : ICommand
        {
            private readonly Func<Task> _executeAsync;
            private readonly Func<object, bool> _canExecute;
            private readonly FileLogger _logger;

            public AsyncRelayCommand(Func<Task> executeAsync, Func<object, bool> canExecute = null, FileLogger logger = null)
            {
                _executeAsync = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));
                _canExecute = canExecute;
                _logger = logger ?? new FileLogger("ProductsViewModel");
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
                    UiErrorHandler.Handle(ex, _logger, "Products AsyncRelayCommand failed");
                }
            }
            public event EventHandler CanExecuteChanged;
            public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

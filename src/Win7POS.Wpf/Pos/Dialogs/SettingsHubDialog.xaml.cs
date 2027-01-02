using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Input;
using Win7POS.Wpf.Chrome;
using Win7POS.Wpf.Localization;

namespace Win7POS.Wpf.Pos.Dialogs
{
    // Owned by the shell. A write may outlive the hub that requested it.
    internal sealed class PreferenceFeedback
    {
        private int _version;
        internal string StatusKey { get; private set; }
        internal event Action Changed;

        internal int Begin()
        {
            int version = ++_version;
            StatusKey = "settings.saving";
            Changed?.Invoke();
            return version;
        }

        internal bool Complete(int version, bool saved)
        {
            if (version != _version) return false;
            StatusKey = saved ? "settings.saved" : "settings.saveFailed";
            Changed?.Invoke();
            return true;
        }
    }

    public partial class SettingsHubDialog : DialogShellWindow
    {
        public event EventHandler ShopDataRequested;
        public event EventHandler PrinterSettingsRequested;
        public event EventHandler DatabaseMaintenanceRequested;
        public event EventHandler UsersRolesRequested;
        public event EventHandler AboutRequested;
        public event EventHandler OnlineAccessRequested;
        public event EventHandler SyncCenterRequested;
        public event EventHandler CustomerDisplayRequested;
        public event EventHandler<string> LanguageChangedRequested;
        public event EventHandler<CartViewMode> CartViewModeChangedRequested;

        private CartViewMode _cartViewMode;
        private readonly bool _recoveryMode;
        private PosViewModel _pos;
        private PreferenceFeedback _language, _cart;

        internal void ObservePreferences(PosViewModel pos, PreferenceFeedback language, PreferenceFeedback cart)
        {
            _pos = pos;
            _language = language;
            _cart = cart;
            language.Changed += RefreshValues;
            cart.Changed += RefreshValues;
            PosLocalization.Current.LanguageChanged += OnLanguageChanged;
            Closed += OnHubClosed;
            RefreshValues();
        }

        private void OnLanguageChanged(object sender, EventArgs e) => RefreshValues();
        private void OnHubClosed(object sender, EventArgs e) => StopObserving();

        internal void StopObserving()
        {
            if (_language == null) return;
            Closed -= OnHubClosed;
            PosLocalization.Current.LanguageChanged -= OnLanguageChanged;
            _language.Changed -= RefreshValues;
            _cart.Changed -= RefreshValues;
            _language = _cart = null;
            _pos = null;
        }

        private void RefreshValues()
        {
            if (_pos != null) _cartViewMode = _pos.CartViewMode;
            SetDetail(LanguageDetail, PosLocalization.T("settings.currentLanguage"), _language);
            SetDetail(CartViewDetail, PosLocalization.T(_cartViewMode == CartViewMode.Grid
                ? "settings.cartView.grid" : "settings.cartView.rows"), _cart);
            if (_pos != null) PrinterSettingsDetail.Text = _pos.PrinterConfiguration;
        }

        private static void SetDetail(System.Windows.Controls.TextBlock detail, string value, PreferenceFeedback feedback)
        {
            var key = feedback?.StatusKey;
            detail.Text = key == null ? value : value + "  ·  " + PosLocalization.T(key);
            detail.Foreground = key == "settings.saveFailed" ? Brushes.DarkRed
                : key == "settings.saved" ? Brushes.DarkGreen : (Brush)detail.FindResource("PrimaryBrush");
        }

        private void OnCardsSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!e.WidthChanged) return;
            int columns = _recoveryMode || e.NewSize.Width < 610 ? 1 : 2;
            StoreSettingsGrid.Columns = WorkstationSettingsGrid.Columns = AdministrationSettingsGrid.Columns = columns;
        }

        protected override void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            if (!IsKeyboardFocusWithin) (_recoveryMode ? OnlineAccessButton : ShopDataButton).Focus();
        }

        public SettingsHubDialog(
            bool recoveryMode = false,
            bool syncDisabled = false,
            CartViewMode cartViewMode = CartViewMode.Rows)
        {
            _recoveryMode = recoveryMode;
            InitializeComponent();
            _cartViewMode = cartViewMode == CartViewMode.Grid
                ? CartViewMode.Grid
                : CartViewMode.Rows;
            RefreshValues();
            if (syncDisabled)
            {
                SyncCenterButton.Visibility = Visibility.Collapsed;
            }

            if (recoveryMode)
            {
                ShopDataButton.Visibility = Visibility.Collapsed;
                PrinterSettingsButton.Visibility = Visibility.Collapsed;
                UsersRolesButton.Visibility = Visibility.Collapsed;
                CustomerDisplayButton.Visibility = Visibility.Collapsed;
                CartViewButton.Visibility = Visibility.Collapsed;
                OnlineAccessButton.Visibility = Visibility.Visible;
                StoreSettingsGrid.Columns = 1;
                WorkstationSettingsGrid.Columns = 1;
                AdministrationSettingsGrid.Columns = 1;
            }
        }

        private void CloseAndRaise(EventHandler handler)
        {
            Close();
            handler?.Invoke(this, EventArgs.Empty);
        }

        private void OnShopDataClick(object sender, RoutedEventArgs e)
        {
            CloseAndRaise(ShopDataRequested);
        }

        private void OnPrinterSettingsClick(object sender, RoutedEventArgs e)
        {
            CloseAndRaise(PrinterSettingsRequested);
        }

        private void OnDatabaseMaintenanceClick(object sender, RoutedEventArgs e)
        {
            CloseAndRaise(DatabaseMaintenanceRequested);
        }

        private void OnUsersRolesClick(object sender, RoutedEventArgs e)
        {
            CloseAndRaise(UsersRolesRequested);
        }

        private void OnAboutClick(object sender, RoutedEventArgs e)
        {
            CloseAndRaise(AboutRequested);
        }

        private void OnOnlineAccessClick(object sender, RoutedEventArgs e)
        {
            CloseAndRaise(OnlineAccessRequested);
        }

        private void OnSyncCenterClick(object sender, RoutedEventArgs e)
        {
            CloseAndRaise(SyncCenterRequested);
        }

        private void OnCustomerDisplayClick(object sender, RoutedEventArgs e)
        {
            CloseAndRaise(CustomerDisplayRequested);
        }

        private void OnLanguageClick(object sender, RoutedEventArgs e)
        {
            var selected = LanguageSettingsDialog.ShowDialog(this);
            if (!string.IsNullOrWhiteSpace(selected))
                LanguageChangedRequested?.Invoke(this, selected);
        }

        private void OnCartViewClick(object sender, RoutedEventArgs e)
        {
            var selected = CartViewSettingsDialog.ShowDialog(this, _cartViewMode);
            if (!selected.HasValue) return;
            CartViewModeChangedRequested?.Invoke(this, selected.Value);
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (!e.Handled && e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}

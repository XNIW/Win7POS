using System;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;
using Win7POS.Core.Pos;
using Win7POS.Core.Util;
using Win7POS.Wpf.Localization;

namespace Win7POS.Wpf.Pos.Dialogs
{
    public enum DiscountMode { Percent, Amount }

    /// <summary>Contesto per anteprima sconto: riga selezionata o carrello.</summary>
    public sealed class DiscountPreviewContext
    {
        public string Barcode { get; set; }
        public string Name { get; set; }
        public int Quantity { get; set; }
        public long OriginalUnitPrice { get; set; }
        public long CurrentFinalUnitPrice { get; set; }
        public int? CurrentDiscountPercent { get; set; }
    }

    public sealed class DiscountViewModel : INotifyPropertyChanged, IDisposable
    {
        private string _valueText = string.Empty;
        private long? _enteredValue;
        private DiscountMode _mode = DiscountMode.Percent;
        private bool _isBusy;
        private bool _applyToWholeCart;

        private readonly string _selectedLineBarcode;
        private readonly bool _hasCartItems;
        private readonly Func<int, long, bool, string, Task<bool>> _onApplyAsync; // percentOrZero, finalPriceMinor (solo amount), isPercent, lineBarcodeOrNull
        private readonly DiscountPreviewContext _previewContext;

        public DiscountViewModel(string selectedLineBarcode, bool hasCartItems, Func<int, long, bool, string, Task<bool>> onApplyAsync, DiscountPreviewContext previewContext = null)
        {
            _selectedLineBarcode = selectedLineBarcode?.Trim();
            _hasCartItems = hasCartItems;
            _onApplyAsync = onApplyAsync ?? throw new ArgumentNullException(nameof(onApplyAsync));
            _previewContext = previewContext;

            DigitCommand = new RelayCommandParam(Digit);
            BackspaceCommand = new RelayCommand(_ => Backspace(), _ => (ValueText ?? string.Empty).Length > 0);
            ConfirmCommand = new AsyncRelayCommand(ConfirmAsync, _ => CanConfirm && !IsBusy);
            CancelCommand = new RelayCommand(_ => RequestClose?.Invoke(false), _ => true);
            PosLocalization.Current.LanguageChanged += OnLanguageChanged;
        }

        private void OnLanguageChanged(object sender, EventArgs e)
        {
            OnPropertyChanged(nameof(ScopeText));
            OnPropertyChanged(nameof(ValueLabel));
            RaisePreviewChanged();
        }

        public void Dispose() => PosLocalization.Current.LanguageChanged -= OnLanguageChanged;

        public bool IsBusy
        {
            get => _isBusy;
            private set { _isBusy = value; OnPropertyChanged(); RaiseCanExecuteChanged(); }
        }

        public DiscountMode Mode
        {
            get => _mode;
            set
            {
                if (_mode == value) return;
                _mode = value;
                _applyToWholeCart = false;
                ValueText = string.Empty;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsPercentMode));
                OnPropertyChanged(nameof(IsAmountMode));
                OnPropertyChanged(nameof(ApplyToWholeCart));
                OnPropertyChanged(nameof(ValueLabel));
                OnPropertyChanged(nameof(ScopeText));
            }
        }

        public bool ApplyToWholeCart
        {
            get => _applyToWholeCart;
            set
            {
                var whole = IsPercentMode && value;
                if (_applyToWholeCart == whole) return;
                _applyToWholeCart = whole;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ScopeText));
                OnPropertyChanged(nameof(InvalidEntry));
                OnPropertyChanged(nameof(CanConfirm));
                RaisePreviewChanged();
                RaiseCanExecuteChanged();
            }
        }

        public string ScopeText => ApplyToWholeCart
            ? PosLocalization.Current.Text("discount.scopeCart")
            : PosLocalization.Current.Text("discount.scopeProduct");

        public bool IsPercentMode
        {
            get => Mode == DiscountMode.Percent;
            set { if (value) Mode = DiscountMode.Percent; }
        }
        public bool IsAmountMode
        {
            get => Mode == DiscountMode.Amount;
            set { if (value) Mode = DiscountMode.Amount; }
        }

        public string ValueLabel => IsPercentMode
            ? PosLocalization.Current.Text("discount.valuePercent")
            : PosLocalization.Current.Text("discount.valueAmount");

        public string ValueText
        {
            get => _valueText;
            set
            {
                _valueText = value ?? string.Empty;
                _enteredValue = ParseEntry(_valueText, IsPercentMode);
                OnPropertyChanged();
                OnPropertyChanged(nameof(ValueInt));
                OnPropertyChanged(nameof(ValueLong));
                OnPropertyChanged(nameof(CanConfirm));
                OnPropertyChanged(nameof(InvalidEntry));
                RaisePreviewChanged();
                RaiseCanExecuteChanged();
            }
        }

        // CLP is integral. Keep correctly grouped amounts, never strip arbitrary
        // characters or turn overflow, a blank field or a mode change into zero.
        private static long? ParseEntry(string input, bool percent)
        {
            var text = input.Trim();
            if (text.Length == 0 || text.Length > 25) return null;
            if (!percent)
            {
                var index = text.IndexOfAny(new[] { '.', ',', ' ' });
                if (index >= 0)
                {
                    if (index < 1 || index > 3) return null;
                    var groups = text.Split(text[index]);
                    for (int i = 1; i < groups.Length; i++)
                        if (groups[i].Length != 3) return null;
                    text = string.Concat(groups);
                }
            }
            if (text.Length > 19) return null;
            foreach (var c in text)
                if (c < '0' || c > '9') return null;
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                (percent && number > 100)) return null;
            return number;
        }

        private void RaisePreviewChanged()
        {
            OnPropertyChanged(nameof(PreviewFinalUnitPrice));
            OnPropertyChanged(nameof(PreviewFinalLineTotal));
            OnPropertyChanged(nameof(PreviewFinalLineTotalDisplay));
            OnPropertyChanged(nameof(ShowPreview));
            OnPropertyChanged(nameof(OriginalPriceDisplay));
            OnPropertyChanged(nameof(PreviewFinalPriceDisplay));
            OnPropertyChanged(nameof(PreviewDiscountPercentDisplay));
            OnPropertyChanged(nameof(PreviewDiscountAmountDisplay));
            OnPropertyChanged(nameof(HasPreviewDiscount));
            OnPropertyChanged(nameof(IsRemovingDiscount));
        }

        public int ValueInt => IsPercentMode && _enteredValue.HasValue ? (int)_enteredValue.Value : -1;
        public long ValueLong => IsAmountMode ? _enteredValue ?? -1 : -1;

        public bool HasLineSelected => _hasCartItems && !string.IsNullOrEmpty(_selectedLineBarcode) &&
            !DiscountKeys.IsEconomicAdjustment(_selectedLineBarcode) &&
            _previewContext != null && _previewContext.Barcode == _selectedLineBarcode &&
            _previewContext.Quantity > 0 && OriginalUnitPrice > 0 &&
            OriginalUnitPrice <= long.MaxValue / _previewContext.Quantity;

        public bool CanConfirm => _enteredValue.HasValue && (IsPercentMode
            ? (ApplyToWholeCart ? _hasCartItems : HasLineSelected)
            : IsAmountMode && HasLineSelected && _enteredValue.Value <= OriginalUnitPrice);

        public bool InvalidEntry => ValueText.Length > 0 && !CanConfirm;

        /// <summary>Prezzo unitario originale (sempre unitario, non totale riga).</summary>
        public long OriginalUnitPrice => _previewContext?.OriginalUnitPrice ?? 0;

        /// <summary>Anteprima prezzo finale unitario (coerente con applicazione che usa finalUnitPriceMinor).</summary>
        public long PreviewFinalUnitPrice
        {
            get
            {
                if (!ShowPreview || !CanConfirm) return 0;
                return IsPercentMode ? OriginalUnitPrice - PosSession.PercentAmount(OriginalUnitPrice, ValueInt) : ValueLong;
            }
        }

        public string OriginalPriceDisplay => MoneyClp.Format(OriginalUnitPrice);
        public long PreviewFinalLineTotal
        {
            get
            {
                if (!ShowPreview || !CanConfirm) return 0;
                var quantity = _previewContext.Quantity;
                var gross = checked(OriginalUnitPrice * quantity);
                return IsPercentMode ? gross - PosSession.PercentAmount(gross, ValueInt)
                    : checked(PreviewFinalUnitPrice * quantity);
            }
        }
        public string PreviewFinalLineTotalDisplay => CanConfirm ? MoneyClp.Format(PreviewFinalLineTotal) : "—";
        public string PreviewFinalPriceDisplay => CanConfirm ? MoneyClp.Format(PreviewFinalUnitPrice) : "—";
        public string PreviewDiscountPercentDisplay
        {
            get
            {
                if (!HasPreviewDiscount) return string.Empty;
                var pct = (int)Math.Round((OriginalUnitPrice - PreviewFinalUnitPrice) * 100m / OriginalUnitPrice, MidpointRounding.AwayFromZero);
                return pct > 0 ? "-" + pct + "%" : string.Empty;
            }
        }
        public string PreviewDiscountAmountDisplay
        {
            get
            {
                if (!HasPreviewDiscount) return string.Empty;
                var amount = OriginalUnitPrice - PreviewFinalUnitPrice;
                return PosLocalization.Current.Format("pos.status.savings", MoneyClp.Format(amount));
            }
        }
        public bool HasPreviewDiscount => CanConfirm && ShowPreview && PreviewFinalUnitPrice < OriginalUnitPrice;
        public bool IsRemovingDiscount => CanConfirm && ShowPreview && (IsPercentMode ? ValueInt == 0 : PreviewFinalUnitPrice >= OriginalUnitPrice);
        public bool ShowPreview => HasLineSelected && !ApplyToWholeCart;

        public ICommand DigitCommand { get; }
        public ICommand BackspaceCommand { get; }
        public ICommand ConfirmCommand { get; }
        public ICommand CancelCommand { get; }

        public event Action<bool> RequestClose;

        public event PropertyChangedEventHandler PropertyChanged;

        private void Digit(object digit)
        {
            var d = digit as string;
            if (string.IsNullOrEmpty(d)) return;

            if (d == "00")
            {
                if (string.IsNullOrEmpty(ValueText))
                    ValueText = "0";
                else
                    ValueText += "00";
                return;
            }

            if (d.Length != 1) return;
            var c = d[0];

            if (c >= '0' && c <= '9')
            {
                if (string.IsNullOrEmpty(ValueText))
                    ValueText = d;
                else if (ValueText == "0" && c != '0')
                    ValueText = d;
                else
                    ValueText += d;
            }
            else if (c == '.' || c == ',')
            {
                if (IsAmountMode && !ValueText.Contains(".") && !ValueText.Contains(","))
                    ValueText = string.IsNullOrEmpty(ValueText)
                        ? "0" + System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator
                        : ValueText + System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
            }
        }

        private void Backspace()
        {
            var t = ValueText ?? string.Empty;
            if (t.Length <= 1)
                ValueText = string.Empty;
            else
                ValueText = t.Substring(0, t.Length - 1);
        }

        private async Task ConfirmAsync()
        {
            if (IsBusy || !CanConfirm) return;
            var percent = IsPercentMode;
            var target = ApplyToWholeCart ? null : _selectedLineBarcode;
            var amount = _enteredValue.Value;
            IsBusy = true;
            try
            {
                var applied = await _onApplyAsync(percent ? (int)amount : 0, percent ? 0L : amount,
                    percent, target).ConfigureAwait(true);
                if (applied)
                    RequestClose?.Invoke(true);
            }
            finally { IsBusy = false; }
        }

        private void RaiseCanExecuteChanged()
        {
            (BackspaceCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ConfirmCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }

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

        private sealed class RelayCommandParam : ICommand
        {
            private readonly Action<object> _execute;

            public RelayCommandParam(Action<object> execute) => _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            public bool CanExecute(object parameter) => true;
            public void Execute(object parameter) => _execute(parameter);
            public event EventHandler CanExecuteChanged;
            public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }

        private sealed class AsyncRelayCommand : ICommand
        {
            private readonly Func<Task> _execute;
            private readonly Func<object, bool> _canExecute;

            public AsyncRelayCommand(Func<Task> execute, Func<object, bool> canExecute = null)
            {
                _execute = execute ?? throw new ArgumentNullException(nameof(execute));
                _canExecute = canExecute;
            }

            public bool CanExecute(object parameter) => _canExecute == null || _canExecute(parameter);
            public async void Execute(object parameter)
            {
                try
                {
                    await _execute().ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    Win7POS.Wpf.Infrastructure.UiErrorHandler.Handle(ex, null, "Discount AsyncRelayCommand failed");
                }
            }
#pragma warning disable CS0067
            public event EventHandler CanExecuteChanged;
#pragma warning restore CS0067
            public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

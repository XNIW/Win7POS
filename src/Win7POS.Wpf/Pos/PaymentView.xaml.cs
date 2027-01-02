using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Win7POS.Wpf.Pos.Dialogs;

namespace Win7POS.Wpf.Pos
{
    public partial class PaymentView
    {
        public PaymentView()
        {
            InitializeComponent();
        }

        private PaymentViewModel ViewModel => DataContext as PaymentViewModel;

        private void OnPaymentSizeChanged(object sender, SizeChangedEventArgs e)
        {
            // Recover outer whitespace before scrolling. Decide from the host, independent of
            // the previous viewport, so two automatic bars cannot keep each other visible.
            double spareX = e.NewSize.Width - PaymentSurface.MinWidth;
            double spareY = e.NewSize.Height - PaymentSurface.MinHeight;
            double x = Math.Max(0, Math.Min(12, spareX / 2));
            double y = Math.Max(0, Math.Min(12, spareY / 2));
            PaymentViewport.Margin = new Thickness(x, y, x, y);
            var bars = spareX >= 0 && spareY >= 0 ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            PaymentViewport.HorizontalScrollBarVisibility = PaymentViewport.VerticalScrollBarVisibility = bars;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (ViewModel != null)
                ViewModel.RequestCashRefocus += FocusCashBoxAtEnd;

            Unloaded += OnUnloaded;

            Dispatcher.BeginInvoke(new Action(FocusCashBoxSelectAll), DispatcherPriority.Input);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Unloaded -= OnUnloaded;
            if (ViewModel != null)
                ViewModel.RequestCashRefocus -= FocusCashBoxAtEnd;
        }

        private void FocusCashBoxSelectAll()
        {
            if (CashBox == null) return;
            CashBox.Focus();
            Keyboard.Focus(CashBox);
            CashBox.SelectAll();
        }

        private void FocusCashBoxAtEnd()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (CashBox == null) return;
                CashBox.Focus();
                Keyboard.Focus(CashBox);
                var text = CashBox.Text ?? string.Empty;
                CashBox.CaretIndex = text.Length;
                CashBox.SelectionStart = text.Length;
                CashBox.SelectionLength = 0;
            }), DispatcherPriority.ContextIdle);
        }

        private void CashBox_GotFocus(object sender, RoutedEventArgs e)
        {
            if (ViewModel != null)
                ViewModel.ActiveField = PaymentActiveField.Cash;
        }

        private void CashBox_LostFocus(object sender, RoutedEventArgs e) { }

        private void CardBox_GotFocus(object sender, RoutedEventArgs e)
        {
            if (ViewModel != null)
                ViewModel.ActiveField = PaymentActiveField.Card;
        }

        private void CardBox_LostFocus(object sender, RoutedEventArgs e) { }

        private void OnPaymentPreviewKeyDown(object sender, KeyEventArgs e)
        {
            var vm = ViewModel;
            if (vm == null) return;

            var isPlusMainKeyboard = e.Key == Key.OemPlus && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            var isPlusNumpad = e.Key == Key.Add;
            if (isPlusMainKeyboard || isPlusNumpad)
            {
                if (vm.PayAllCardCommand?.CanExecute(null) == true)
                {
                    vm.PayAllCardCommand.Execute(null);
                    e.Handled = true;
                }
                return;
            }

            var isMinusMainKeyboard = e.Key == Key.OemMinus;
            var isMinusNumpad = e.Key == Key.Subtract;
            if (isMinusMainKeyboard || isMinusNumpad)
            {
                if (vm.SetRoundedTotalCommand?.CanExecute(null) == true)
                {
                    vm.SetRoundedTotalCommand.Execute(null);
                    e.Handled = true;
                }
            }
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            var vm = ViewModel;
            if (vm == null) return;

            if (e.Key == Key.Enter)
            {
                if (vm.TryConfirm())
                    e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape)
            {
                vm.Cancel();
                e.Handled = true;
            }
        }

        private void BoletaNumberButton_Click(object sender, RoutedEventArgs e)
        {
            var vm = ViewModel;
            if (vm == null) return;
            var owner = Window.GetWindow(this) ?? Application.Current?.MainWindow;
            if (BoletaNumberDialog.ShowDialog(owner, vm.NextBoletaNumber, out var result))
                vm.NextBoletaNumber = result;
        }
    }
}

using System.Windows;
using Win7POS.Wpf.Chrome;
using Win7POS.Wpf.Infrastructure;

namespace Win7POS.Wpf.Import
{
    public partial class ImportDataDialog : DialogShellWindow
    {
        public ImportDataDialog()
        {
            InitializeComponent();
            DataContext = ImportViewControl.DataContext;
            System.Windows.Input.FocusManager.SetFocusedElement(this, ImportViewControl.SourcePathBox);
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (!(DataContext is ImportViewModel model)) return;
            if (model.IsApplying) e.Cancel = true;
            else model.CancelAnalysis();
        }

        public static void ShowDialog(Window owner)
        {
            var dlg = new ImportDataDialog
            {
                Owner = DialogOwnerHelper.GetSafeOwner(owner)
            };
            WindowSizingHelper.CapMaxHeightToOwner(dlg);
            dlg.ShowDialog();
        }

        private void Annulla_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}

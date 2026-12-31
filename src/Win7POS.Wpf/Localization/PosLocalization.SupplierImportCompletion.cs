using System.Collections.Generic;

namespace Win7POS.Wpf.Localization
{
    public sealed partial class PosLocalization
    {
        private static void AddSupplierImportCompletionTranslations(Dictionary<string, Dictionary<string, string>> catalog)
        {
            catalog["en"]["supplierExcelImport.statusOperationCancelling"] = "Cancelling import operation...";
            catalog["es"]["supplierExcelImport.statusOperationCancelling"] = "Cancelando la operación de importación...";
            catalog["it"]["supplierExcelImport.statusOperationCancelling"] = "Annullamento importazione in corso...";
            catalog["zh-CN"]["supplierExcelImport.statusOperationCancelling"] = "正在取消导入操作...";
            catalog["en"]["supplierExcelImport.statusOperationCancelled"] = "Import operation cancelled. Your draft is preserved; you can review it and retry.";
            catalog["es"]["supplierExcelImport.statusOperationCancelled"] = "Operación de importación cancelada. Se conserva el borrador; puedes revisarlo y volver a intentarlo.";
            catalog["it"]["supplierExcelImport.statusOperationCancelled"] = "Importazione annullata. La bozza è conservata: puoi controllarla e riprovare.";
            catalog["zh-CN"]["supplierExcelImport.statusOperationCancelled"] = "导入操作已取消。草稿已保留，可检查后重试。";
            catalog["en"]["supplierExcelImport.ignoreColumn"] = "Ignore";
            catalog["es"]["supplierExcelImport.ignoreColumn"] = "Ignorar";
            catalog["it"]["supplierExcelImport.ignoreColumn"] = "Ignora";
            catalog["zh-CN"]["supplierExcelImport.ignoreColumn"] = "忽略";
            catalog["en"]["supplierExcelImport.issueAmbiguousRole"] = "Column {0} is ambiguous. Select a field (retailPrice for selling price) and enable the column, or select Ignore.";
            catalog["es"]["supplierExcelImport.issueAmbiguousRole"] = "La columna {0} es ambigua. Elige un campo (retailPrice para el precio de venta) y activa la columna o marca Ignorar.";
            catalog["it"]["supplierExcelImport.issueAmbiguousRole"] = "La colonna {0} è ambigua. Scegli un campo (retailPrice per il prezzo di vendita) e attiva la colonna oppure seleziona Ignora.";
            catalog["zh-CN"]["supplierExcelImport.issueAmbiguousRole"] = "第 {0} 列含义不明确。请选择字段（售价选 retailPrice）并启用该列，或勾选“忽略”。";
            catalog["en"]["supplierExcelImport.issueAmbiguousColumns"] = "Columns {1} map to {0}. Keep just one or change the mapping.";
            catalog["es"]["supplierExcelImport.issueAmbiguousColumns"] = "Las columnas {1} corresponden a {0}. Deja solo una o cambia la asignación.";
            catalog["it"]["supplierExcelImport.issueAmbiguousColumns"] = "Le colonne {1} corrispondono a {0}. Mantienine una sola o cambia la mappatura.";
            catalog["zh-CN"]["supplierExcelImport.issueAmbiguousColumns"] = "第 {1} 列都对应 {0}。请只保留一列或更改映射。";
            catalog["en"]["supplierExcelImport.issueInvalidPrice"] = "Invalid price in {0}. Enter a finite value from 0 to {1} with supported decimal precision.";
            catalog["es"]["supplierExcelImport.issueInvalidPrice"] = "Precio no válido en {0}. Introduce un valor finito entre 0 y {1} con precisión decimal admitida.";
            catalog["it"]["supplierExcelImport.issueInvalidPrice"] = "Prezzo non valido in {0}. Inserisci un valore finito da 0 a {1} con precisione decimale supportata.";
            catalog["zh-CN"]["supplierExcelImport.issueInvalidPrice"] = "{0} 中的价格无效。请输入 0 到 {1} 之间的有限值，并使用支持的小数精度。";
            catalog["en"]["supplierExcelImport.issueInvalidText"] = "Invalid text in {0}. Use at most {1} characters and remove control characters.";
            catalog["es"]["supplierExcelImport.issueInvalidText"] = "Texto no válido en {0}. Usa un máximo de {1} caracteres y elimina los caracteres de control.";
            catalog["it"]["supplierExcelImport.issueInvalidText"] = "Testo non valido in {0}. Usa al massimo {1} caratteri e rimuovi i caratteri di controllo.";
            catalog["zh-CN"]["supplierExcelImport.issueInvalidText"] = "{0} 中的文本无效。最多使用 {1} 个字符，并移除控制字符。";
        }
    }
}

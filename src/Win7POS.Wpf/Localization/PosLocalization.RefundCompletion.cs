using System.Collections.Generic;

namespace Win7POS.Wpf.Localization
{
    public sealed partial class PosLocalization
    {
        private static void AddRefundCompletionTranslations(Dictionary<string, Dictionary<string, string>> catalog)
        {
            var entries = new[]
            {
                new TranslationEntry("refund.saved", "Return saved · {0}. Print not requested.", "Devolución guardada · {0}. Impresión no solicitada.", "Reso salvato · {0}. Stampa non richiesta.", "退货已保存 · {0}。未请求打印。"),
                new TranslationEntry("refund.savedPrintAccepted", "Return saved · {0}. Sent to queue.", "Devolución guardada · {0}. Enviada a la cola.", "Reso salvato · {0}. Inviato alla coda.", "退货已保存 · {0}。已发送至队列。"),
                new TranslationEntry("refund.savedPrintFailed", "Return saved · {0}. {1}", "Devolución guardada · {0}. {1}", "Reso salvato · {0}. {1}", "退货已保存 · {0}。{1}"),
                new TranslationEntry("refund.reprintSaved", "Reprint return {0}", "Reimprimir devolución {0}", "Ristampa reso {0}", "重新打印退货单 {0}"),
                new TranslationEntry("refund.reprintAccepted", "Saved return: print request accepted by the channel.", "Devolución guardada: solicitud aceptada por el canal de impresión.", "Reso salvato: richiesta accettata dal canale di stampa.", "已保存的退货单：打印通道已接受请求。")
            };
            foreach (var entry in entries)
            {
                catalog["en"][entry.Key] = entry.En;
                catalog["es"][entry.Key] = entry.Es;
                catalog["it"][entry.Key] = entry.It;
                catalog["zh-CN"][entry.Key] = entry.ZhCn;
            }
        }
    }
}

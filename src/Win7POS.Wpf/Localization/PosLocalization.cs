using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Markup;
using Win7POS.Data.Repositories;
using Win7POS.Wpf.Infrastructure;

namespace Win7POS.Wpf.Localization
{
    public sealed partial class PosLocalization : INotifyPropertyChanged
    {
        public const string DefaultLanguage = "en";

        private static readonly Lazy<Dictionary<string, Dictionary<string, string>>> TranslationCatalog =
            new Lazy<Dictionary<string, Dictionary<string, string>>>(CreateTranslations);

        private static Dictionary<string, Dictionary<string, string>> Translations
        {
            get { return TranslationCatalog.Value; }
        }

        private static readonly HashSet<string> SupportedLanguageCodes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "en", "es", "it", "zh-CN" };

        private static readonly Dictionary<string, string> LanguageAliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "english", "en" },
                { "spanish", "es" },
                { "espanol", "es" },
                { "español", "es" },
                { "italian", "it" },
                { "italiano", "it" },
                { "chinese", "zh-CN" },
                { "zh", "zh-CN" },
                { "zh-cn", "zh-CN" },
                { "zh-hans", "zh-CN" },
                { "中文", "zh-CN" }
            };

        private static bool _frameworkLanguageMetadataApplied;
        private string _currentLanguage = DefaultLanguage;

        private PosLocalization()
        {
            SupportedLanguages = new List<SupportedLanguageOption>
            {
                new SupportedLanguageOption("en", "English"),
                new SupportedLanguageOption("es", "Español"),
                new SupportedLanguageOption("it", "Italiano"),
                new SupportedLanguageOption("zh-CN", "简体中文")
            }.AsReadOnly();

            SetLanguage(DefaultLanguage);
        }

        public static PosLocalization Current { get; } = new PosLocalization();

        public static IReadOnlyList<SupportedLanguageOption> SupportedLanguages { get; private set; }

        public string CurrentLanguage
        {
            get { return _currentLanguage; }
            private set
            {
                if (string.Equals(_currentLanguage, value, StringComparison.Ordinal))
                {
                    return;
                }

                _currentLanguage = value;
                OnPropertyChanged(nameof(CurrentLanguage));
                OnPropertyChanged("Item[]");
                var handler = LanguageChanged;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
        }

        public string this[string key]
        {
            get { return Text(key); }
        }

        public static string T(string key)
        {
            return Current.Text(key);
        }

        public static string F(string key, params object[] args)
        {
            return Current.Format(key, args);
        }

        public event EventHandler LanguageChanged;
        public event PropertyChangedEventHandler PropertyChanged;

        private readonly SemaphoreSlim _languageGate = new SemaphoreSlim(1, 1);

        public async Task LoadAsync(SettingsRepository settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            await _languageGate.WaitAsync().ConfigureAwait(true);
            try
            {
                var stored = await Task.Run(() => settings.GetStringAsync(AppSettingKeys.UiLanguage)).ConfigureAwait(true);
                SetLanguage(stored);
            }
            finally { _languageGate.Release(); }
        }

        public async Task SetLanguageAsync(SettingsRepository settings, string languageCode)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            var normalized = NormalizeLanguage(languageCode);
            await _languageGate.WaitAsync().ConfigureAwait(true);
            try
            {
                await Task.Run(() => settings.SetStringAsync(AppSettingKeys.UiLanguage, normalized)).ConfigureAwait(true);
                SetLanguage(normalized);
            }
            finally { _languageGate.Release(); }
        }

        public string SetLanguage(string languageCode)
        {
            var normalized = NormalizeLanguage(languageCode);
            ApplyCulture(normalized);
            CurrentLanguage = normalized;
            return normalized;
        }

        public static string NormalizeLanguage(string languageCode)
        {
            var normalized = (languageCode ?? string.Empty).Trim();

            if (normalized.Length == 0)
            {
                return DefaultLanguage;
            }

            if (SupportedLanguageCodes.Contains(normalized))
            {
                return string.Equals(normalized, "zh-CN", StringComparison.OrdinalIgnoreCase)
                    ? "zh-CN"
                    : normalized.ToLowerInvariant();
            }

            string alias;
            if (LanguageAliases.TryGetValue(normalized, out alias))
            {
                return alias;
            }

            var dashIndex = normalized.IndexOf('-');
            if (dashIndex > 0 && LanguageAliases.TryGetValue(normalized.Substring(0, dashIndex), out alias))
            {
                return alias;
            }

            return DefaultLanguage;
        }

        public string Text(string key)
        {
            var normalizedKey = (key ?? string.Empty).Trim();
            if (normalizedKey.Length == 0)
            {
                return string.Empty;
            }

            string value;
            Dictionary<string, string> active;
            if (Translations.TryGetValue(CurrentLanguage, out active) &&
                active.TryGetValue(normalizedKey, out value))
            {
                return value;
            }

            Dictionary<string, string> english;
            if (Translations.TryGetValue(DefaultLanguage, out english) &&
                english.TryGetValue(normalizedKey, out value))
            {
                return value;
            }

            if (Debugger.IsAttached)
            {
                Debug.WriteLine("[i18n] Missing POS key: " + normalizedKey);
            }

            return "[missing:" + normalizedKey + "]";
        }

        public string TextForLanguage(string languageCode, string key)
        {
            var normalizedKey = (key ?? string.Empty).Trim();
            if (normalizedKey.Length == 0) return string.Empty;

            var language = NormalizeLanguage(languageCode);
            if (Translations.TryGetValue(language, out var selected) &&
                selected.TryGetValue(normalizedKey, out var value))
            {
                return value;
            }

            return Translations[DefaultLanguage].TryGetValue(normalizedKey, out value)
                ? value
                : "[missing:" + normalizedKey + "]";
        }

        public string FormatForLanguage(string languageCode, string key, params object[] args)
        {
            var template = TextForLanguage(languageCode, key);
            try
            {
                return string.Format(
                    CultureInfo.GetCultureInfo(CultureNameForLanguage(languageCode)),
                    template,
                    args ?? new object[0]);
            }
            catch (FormatException)
            {
                return template;
            }
        }

        public string Format(string key, params object[] args)
        {
            var template = Text(key);
            try
            {
                return string.Format(CultureInfo.CurrentCulture, template, args ?? new object[0]);
            }
            catch (FormatException)
            {
                return template;
            }
        }

        private static void ApplyCulture(string languageCode)
        {
            var cultureName = CultureNameForLanguage(languageCode);
            var culture = CultureInfo.GetCultureInfo(cultureName);
            var xmlLanguage = XmlLanguage.GetLanguage(culture.IetfLanguageTag);
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            Thread.CurrentThread.CurrentCulture = culture;
            Thread.CurrentThread.CurrentUICulture = culture;

            ApplyDefaultFrameworkLanguage(xmlLanguage);
            ApplyLanguageToOpenWindows(xmlLanguage);
        }

        private static void ApplyDefaultFrameworkLanguage(XmlLanguage language)
        {
            if (_frameworkLanguageMetadataApplied)
            {
                return;
            }

            try
            {
                FrameworkElement.LanguageProperty.OverrideMetadata(
                    typeof(FrameworkElement),
                    new FrameworkPropertyMetadata(language));
                _frameworkLanguageMetadataApplied = true;
            }
            catch (InvalidOperationException)
            {
                _frameworkLanguageMetadataApplied = true;
            }
        }

        private static void ApplyLanguageToOpenWindows(XmlLanguage language)
        {
            var application = Application.Current;
            if (application == null)
            {
                return;
            }

            Action apply = () =>
            {
                foreach (Window window in application.Windows)
                {
                    if (window != null)
                    {
                        window.Language = language;
                    }
                }

                if (application.MainWindow != null)
                {
                    application.MainWindow.Language = language;
                }
            };

            var dispatcher = application.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(apply);
                return;
            }

            apply();
        }

        private static string CultureNameForLanguage(string languageCode)
        {
            switch (NormalizeLanguage(languageCode))
            {
                case "es":
                    return "es-CL";
                case "it":
                    return "it-IT";
                case "zh-CN":
                    return "zh-CN";
                default:
                    return "en-US";
            }
        }

        private static Dictionary<string, Dictionary<string, string>> CreateTranslations()
        {
            var catalog = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            catalog["en"] = new Dictionary<string, string>(StringComparer.Ordinal);
            catalog["es"] = new Dictionary<string, string>(StringComparer.Ordinal);
            catalog["it"] = new Dictionary<string, string>(StringComparer.Ordinal);
            catalog["zh-CN"] = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var entry in Entries)
            {
                catalog["en"][entry.Key] = entry.En;
                catalog["es"][entry.Key] = entry.Es;
                catalog["it"][entry.Key] = entry.It;
                catalog["zh-CN"][entry.Key] = entry.ZhCn;
            }

            foreach (var entry in SecondaryEntries())
            {
                catalog["en"][entry.Key] = entry.En;
                catalog["es"][entry.Key] = entry.Es;
                catalog["it"][entry.Key] = entry.It;
                catalog["zh-CN"][entry.Key] = entry.ZhCn;
            }

            foreach (var entry in ReachableLegacyEntries())
            {
                catalog["en"][entry.Key] = entry.En;
                catalog["es"][entry.Key] = entry.Es;
                catalog["it"][entry.Key] = entry.It;
                catalog["zh-CN"][entry.Key] = entry.ZhCn;
            }

            AddOperationsTranslations(catalog);
            AddRefundCompletionTranslations(catalog);
            AddSupplierImportCompletionTranslations(catalog);
            AddPriceHistoryCompletionTranslations(catalog);
            AddImportRecoveryTranslations(catalog);
            AddHardwareTranslations(catalog);
            AddCustomerDisplayPolishTranslations(catalog);
            AddStockQuantityTranslations(catalog);
            AddAnalyticalReportTranslations(catalog);
            AddHistoricalImportTranslations(catalog);
            return catalog;
        }

        private void OnPropertyChanged(string propertyName)
        {
            var handler = PropertyChanged;
            if (handler != null)
            {
                handler(this, new PropertyChangedEventArgs(propertyName));
            }
        }

        private static readonly TranslationEntry[] Entries =
        {
            new TranslationEntry("common.add", "Add", "Agregar", "Aggiungi", "添加"),
            new TranslationEntry("common.backspace", "Del", "Borrar", "Canc", "删除"),
            new TranslationEntry("common.cancel", "Cancel", "Cancelar", "Annulla", "取消"),
            new TranslationEntry("common.ok", "OK", "Aceptar", "OK", "确定"),
            new TranslationEntry("common.card", "Card", "Tarjeta", "Carta", "银行卡"),
            new TranslationEntry("common.cash", "Cash", "Efectivo", "Contanti", "现金"),
            new TranslationEntry("common.close", "Close", "Cerrar", "Chiudi", "关闭"),
            new TranslationEntry("common.confirm", "Confirm", "Confirmar", "Conferma", "确认"),
            new TranslationEntry("common.document", "Document", "Documento", "Documento", "凭证"),
            new TranslationEntry("common.loading", "Processing...", "Procesando...", "Elaborazione in corso...", "处理中..."),
            new TranslationEntry("common.login", "Sign in", "Acceder", "Accedi", "登录"),
            new TranslationEntry("common.open", "Open", "Abrir", "Apri", "打开"),
            new TranslationEntry("common.pay", "Pay", "Pagar", "Paga", "付款"),
            new TranslationEntry("common.price", "Price", "Precio", "Prezzo", "价格"),
            new TranslationEntry("common.product", "Product", "Producto", "Prodotto", "商品"),
            new TranslationEntry("common.quantity", "Qty", "Cant.", "Q.ta", "数量"),
            new TranslationEntry("common.sale", "Sale:", "Venta:", "Vendita:", "销售："),
            new TranslationEntry("common.time", "Date/time:", "Fecha/hora:", "Data/Ora:", "日期/时间："),
            new TranslationEntry("common.total", "Total", "Total", "Totale", "总计"),
            new TranslationEntry("common.unavailableShort", "-", "-", "-", "-"),
            new TranslationEntry("common.userPermissionDenied", "Permission denied", "Permiso denegado", "Permesso negato", "权限被拒绝"),
            new TranslationEntry("permission.denied.diagnostic", "Permission denied. Current role: {0}. Missing permission: {1}.", "Permiso denegado. Rol actual: {0}. Permiso faltante: {1}.", "Permesso negato. Ruolo corrente: {0}. Permesso mancante: {1}.", "权限被拒绝。当前角色：{0}。缺少权限：{1}。"),

            new TranslationEntry("shell.aboutSupport", "About / Support", "Acerca de / Soporte", "About / Support", "关于 / 支持"),
            new TranslationEntry("shell.changeLock", "Change / Lock", "Cambiar / Bloquear", "Cambia / Blocca", "切换 / 锁定"),
            new TranslationEntry("shell.changeLockTooltip", "Change operator or lock session", "Cambiar operador o bloquear sesion", "Cambia operatore o blocca sessione", "切换操作员或锁定会话"),
            new TranslationEntry("shell.dailyClose", "Daily close", "Cierre de caja", "Chiusura cassa", "日结"),
            new TranslationEntry("shell.management", "Management", "Gestion", "Gestione", "管理"),
            new TranslationEntry("shell.menu", "Menu", "Menu", "Menu", "菜单"),
            new TranslationEntry("shell.navigation", "Navigation", "Navegacion", "Navigazione", "导航"),
            new TranslationEntry("shell.openCashDrawer", "Open cash drawer", "Abrir caja", "Apri cassa", "打开钱箱"),
            new TranslationEntry("shell.openCashDrawerTooltip", "Opens the cash drawer when configured", "Abre la caja si esta configurada", "Apre il cassetto portamonete se configurato", "配置后打开钱箱"),
            new TranslationEntry("shell.operator", "Operator:", "Operador:", "Operatore:", "操作员："),
            new TranslationEntry("shell.officialShopData", "Official shop data", "Datos oficiales del local", "Dati negozio ufficiali", "官方店铺数据"),
            new TranslationEntry("shell.printerSettings", "Printer settings", "Configuracion de impresora", "Impostazioni stampante", "打印机设置"),
            new TranslationEntry("shell.products", "Products", "Productos", "Prodotti", "商品"),
            new TranslationEntry("shell.salesRegister", "Sales register", "Registro de ventas", "Registro vendite", "销售登记"),
            new TranslationEntry("shell.settings", "Settings", "Configuracion", "Impostazioni", "设置"),
            new TranslationEntry("shell.support", "Support", "Soporte", "Supporto", "支持"),
            new TranslationEntry("shell.syncUnavailable", "Sync: status unavailable", "Sync: estado no disponible", "Sync: stato non disponibile", "同步：状态不可用"),
            new TranslationEntry("shell.usersRoles", "Users and roles", "Usuarios y roles", "Utenti e ruoli", "用户和角色"),

            new TranslationEntry("sync.attention", "attention", "atencion", "attenzione", "注意"),
            new TranslationEntry("sync.blocked", "Blocked", "Bloqueadas", "Bloccate", "已阻塞"),
            new TranslationEntry("sync.blockedAttention", "Blocked/attention", "Bloqueadas/atencion", "Bloccate/attenzione", "已阻塞/需注意"),
            new TranslationEntry("sync.blockedSales", "Blocked sales", "Ventas bloqueadas", "Vendite bloccate", "已阻塞销售"),
            new TranslationEntry("sync.callSupport", "Call manager/support.", "Llamar a gerente/soporte.", "Chiamare manager/assistenza.", "请联系经理/支持。"),
            new TranslationEntry("sync.catalog", "Catalog", "Catalogo", "Catalogo", "目录"),
            new TranslationEntry("sync.catalogBootstrap", "Catalog bootstrap", "Bootstrap catalogo", "Bootstrap catalogo", "目录初始化"),
            new TranslationEntry("sync.catalogWarnings", "Catalog display warnings: {0}; products {1}; categories {2}; suppliers {3}; normalized {4}; controls removed {5}; replacements {6}; fallbacks {7}.", "Avisos de texto del catalogo: {0}; productos {1}; categorias {2}; proveedores {3}; normalizados {4}; controles eliminados {5}; reemplazos {6}; alternativas {7}.", "Avvisi testo catalogo: {0}; prodotti {1}; categorie {2}; fornitori {3}; normalizzati {4}; controlli rimossi {5}; sostituzioni {6}; fallback {7}.", "目录显示文本提示：{0}；商品 {1}；类别 {2}；供应商 {3}；已规范化 {4}；已移除控制字符 {5}；替换字符 {6}；回退 {7}。"),
            new TranslationEntry("sync.catalogWarningsNone", "No active catalog display warnings.", "No hay avisos activos de texto del catalogo.", "Nessun avviso attivo sul testo catalogo.", "没有活动的目录显示文本提示。"),
            new TranslationEntry("pos.status.catalogWarningsAvailable", "Catalog synchronized with {0} display-name warnings. Sales are available.", "Catalogo sincronizado con {0} avisos en nombres. Las ventas estan disponibles.", "Catalogo sincronizzato con {0} avvisi sui nomi. Le vendite sono disponibili.", "目录已同步，名称有 {0} 条提示。可以销售。"),
            new TranslationEntry("pos.status.viewDetails", "View details", "Ver detalles", "Visualizza dettagli", "查看详情"),
            new TranslationEntry("sync.catalogBootstrapFailed", "Catalog bootstrap failed", "Bootstrap catalogo fallido", "Bootstrap catalogo fallito", "目录初始化失败"),
            new TranslationEntry("sync.catalogCompleteness", "Catalog completeness", "Integridad del catalogo", "Completezza catalogo", "目录完整性"),
            new TranslationEntry("sync.catalogCompletenessMismatch", "Mismatch", "No coincide", "Non corrisponde", "不匹配"),
            new TranslationEntry("sync.catalogCompletenessUnverified", "Not verified", "No verificado", "Non verificato", "未验证"),
            new TranslationEntry("sync.catalogCompletenessVerified", "Verified (counts and identities)", "Verificado (conteos e identidades)", "Verificato (conteggi e identita)", "已验证（计数和标识）"),
            new TranslationEntry("sync.catalogInterruptedResume", "Catalog download interrupted, resume available", "Descarga catalogo interrumpida, reanudacion disponible", "Download interrotto, ripresa disponibile", "目录下载中断，可继续"),
            new TranslationEntry("sync.catalogLocalCounts", "Rows at last full check", "Filas en la ultima comprobacion completa", "Righe all'ultimo controllo completo", "上次完整检查时的行数"),
            new TranslationEntry("sync.catalogModeDelta", "incremental (delta)", "incremental (delta)", "incrementale (delta)", "增量（delta）"),
            new TranslationEntry("sync.catalogModeFullRefresh", "full refresh", "actualizacion completa", "aggiornamento completo", "完整刷新"),
            new TranslationEntry("sync.catalogNeverDownloaded", "Catalog never downloaded", "Catalogo nunca descargado", "Catalogo mai scaricato", "目录从未下载"),
            new TranslationEntry("sync.catalogPartial", "Catalog partial", "Catalogo parcial", "Catalogo parziale", "目录部分同步"),
            new TranslationEntry("sync.catalogPreparing", "Preparing catalog", "Preparando catalogo", "Preparazione catalogo", "正在准备目录"),
            new TranslationEntry("sync.catalogReady", "Catalog ready", "Catalogo listo", "Catalogo pronto", "目录已就绪"),
            new TranslationEntry("sync.catalogUpdating", "Catalog updating", "Actualizando catalogo", "Catalogo in aggiornamento", "正在更新目录"),
            new TranslationEntry("sync.catalogSaleSafe", "Catalog sale-safe", "Catalogo seguro para venta", "Catalogo sicuro per vendita", "目录可安全销售"),
            new TranslationEntry("sync.catalogNotSaleSafe", "Catalog not ready for sales", "Catalogo no listo para vender", "Catalogo non pronto per la vendita", "目录尚未可销售"),
            new TranslationEntry("sync.catalogRepairNotRequired", "Catalog repair not required", "No se requiere reparar el catalogo", "Riparazione catalogo non richiesta", "无需修复目录"),
            new TranslationEntry("sync.catalogRepairRequired", "Catalog repair required", "Se requiere reparar el catalogo", "Riparazione catalogo richiesta", "需要修复目录"),
            new TranslationEntry("sync.catalogSyncMode", "Catalog sync mode", "Modo sync catalogo", "Modalita sync catalogo", "目录同步模式"),
            new TranslationEntry("sync.catalogVerificationPending", "Catalog verification is not available yet", "La verificacion del catalogo aun no esta disponible", "La verifica catalogo non e ancora disponibile", "目录验证尚不可用"),
            new TranslationEntry("sync.catalogVerifiedAt", "Verified at", "Verificado el", "Verificato il", "验证时间"),
            new TranslationEntry("sync.categories", "categories", "categorias", "categorie", "分类"),
            new TranslationEntry("sync.device", "Device", "Dispositivo", "Dispositivo", "设备"),
            new TranslationEntry("sync.inProgress", "Sync in progress", "Sync en curso", "Sync in corso", "同步中"),
            new TranslationEntry("sync.lastCatalog", "Last catalog", "Ultimo catalogo", "Ultimo catalogo", "最近目录"),
            new TranslationEntry("sync.lastCatalogError", "Last catalog error", "Ultimo error catalogo", "Ultimo errore catalogo", "最近目录错误"),
            new TranslationEntry("sync.lastRestore", "Last restore", "Ultimo restore", "Ultimo restore", "最近恢复"),
            new TranslationEntry("sync.lastSaleSent", "Last sale sent", "Ultima venta enviada", "Ultima vendita inviata", "最近发送销售"),
            new TranslationEntry("sync.lastSalesError", "Last sales error", "Ultimo error ventas", "Ultimo errore vendite", "最近销售错误"),
            new TranslationEntry("sync.localSaleDoNotDelete", "Sync attention: sale saved locally; do not delete data.", "Atencion sync: venta guardada localmente; no borrar datos.", "Attenzione sync: vendita salvata localmente; non cancellare dati.", "同步注意：销售已保存在本地；不要删除数据。"),
            new TranslationEntry("sync.never", "never", "nunca", "mai", "从未"),
            new TranslationEntry("sync.noBlockedSales", "Sync attention: no blocked sales.", "Atencion sync: no hay ventas bloqueadas.", "Attenzione sync: nessuna vendita bloccata.", "同步注意：没有已阻塞销售。"),
            new TranslationEntry("sync.none", "none", "ninguno", "nessuno", "无"),
            new TranslationEntry("sync.notConnected", "Not connected", "No conectado", "Non collegato", "未连接"),
            new TranslationEntry("sync.offlineStaff", "offline staff", "staff offline", "staff offline", "离线员工"),
            new TranslationEntry("sync.online", "Online", "Online", "Online", "在线"),
            new TranslationEntry("sync.payments", "payments", "pagos", "pagamenti", "付款"),
            new TranslationEntry("sync.pendingCatalogImports", "Catalog imports", "Importaciones catalogo", "Import catalogo", "目录导入"),
            new TranslationEntry("sync.articleChanges", "Article changes", "Cambios de articulos", "Modifiche articoli", "商品变更"),
            new TranslationEntry("sync.productImages", "Product images", "Imagenes de productos", "Immagini prodotto", "商品图片"),
            new TranslationEntry("sync.productImageStatus", "Product image status", "Estado de imagenes de productos", "Stato immagini prodotto", "商品图片状态"),
            new TranslationEntry("sync.articleStatus", "Pending: {0} | In progress: {1} | Retry: {2} | Blocked: {3} | Completed since last view: {4} | Articles: {5} | Last code: {6}", "Pendientes: {0} | En curso: {1} | Reintentos: {2} | Bloqueados: {3} | Completados desde la ultima vista: {4} | Articulos: {5} | Ultimo codigo: {6}", "In attesa: {0} | In corso: {1} | Retry: {2} | Bloccati: {3} | Completati dall'ultima visualizzazione: {4} | Articoli: {5} | Ultimo codice: {6}", "待处理：{0} | 进行中：{1} | 重试：{2} | 已阻塞：{3} | 自上次查看后完成：{4} | 商品：{5} | 最近代码：{6}"),
            new TranslationEntry("sync.articleConflictNotice", "Article change not synchronized. Check synchronization details.", "Cambio de articulo no sincronizado. Revisa los detalles de sincronizacion.", "Modifica articolo non sincronizzata. Controlla i dettagli di sincronizzazione.", "商品变更未同步。请检查同步详情。"),
            new TranslationEntry("sync.pendingSales", "Queued sales", "Ventas en cola", "Vendite in coda", "排队销售"),
            new TranslationEntry("sync.policyUnavailable", "POS policy: unavailable from server.", "Policy POS: no disponible desde servidor.", "Policy POS: non disponibile dal server.", "POS 策略：服务器不可用。"),
            new TranslationEntry("sync.products", "products", "productos", "prodotti", "商品"),
            new TranslationEntry("sync.reason", "reason", "motivo", "motivo", "原因"),
            new TranslationEntry("sync.reconnectSession", "Reconnect session", "Reconectar sesion", "Sessione da ricollegare", "重新连接会话"),
            new TranslationEntry("sync.requiresAttention", "Requires attention", "Requiere atencion", "Richiede attenzione", "需要注意"),
            new TranslationEntry("sync.restoreNeedsReview", "DB restore: verify synchronization status.", "Restore DB: verificar estado de sincronizacion.", "Restore DB: verificare stato sincronizzazione.", "数据库恢复：请验证同步状态。"),
            new TranslationEntry("sync.restoreNoReview", "DB restore: no sync review required.", "Restore DB: no requiere revision sync.", "Restore DB: nessuna revisione sync richiesta.", "数据库恢复：无需同步审核。"),
            new TranslationEntry("sync.restoreVerifyBeforeClose", "After restore, verify sync status before closing the intervention.", "Despues de restore, verificar estado sync antes de cerrar la intervencion.", "Dopo restore verificare stato sincronizzazione prima di chiudere intervento.", "恢复后，在结束处理前请验证同步状态。"),
            new TranslationEntry("sync.safeStart", "Safe start: online sync disabled for this launch", "Inicio seguro: sync online deshabilitada en este inicio", "Safe start: online sync disabled for this launch", "安全启动：本次启动禁用在线同步"),
            new TranslationEntry("sync.safeStartTooltip", "Safe start: heartbeat, sales sync, catalog pull and trusted-session refresh are disabled for this launch.", "Inicio seguro: heartbeat, sync ventas, catalog pull y refresh de sesion confiable deshabilitados en este inicio.", "Safe start: heartbeat, sales sync, catalog pull and trusted-session refresh are disabled for this launch.", "安全启动：本次启动禁用心跳、销售同步、目录拉取和可信会话刷新。"),
            new TranslationEntry("sync.sessionVerified", "Session verified", "Sesion verificada", "Sessione verificata", "会话已验证"),
            new TranslationEntry("sync.statusPrefix", "Sync: {0}", "Sync: {0}", "Sync: {0}", "同步：{0}"),
            new TranslationEntry("sync.shop", "Shop", "Negocio", "Negozio", "店铺"),
            new TranslationEntry("sync.staffOnline", "Online staff", "Staff online", "Staff online", "在线员工"),
            new TranslationEntry("sync.suppliers", "suppliers", "proveedores", "fornitori", "供应商"),
            new TranslationEntry("sync.toRetry", "To retry", "A reintentar", "Da ritentare", "待重试"),
            new TranslationEntry("sync.unavailable", "unavailable", "no disponible", "non disponibile", "不可用"),
            new TranslationEntry("sync.versionUnavailable", "version unavailable", "version no disponible", "versione non disponibile", "版本不可用"),
            new TranslationEntry("sync.center.open", "Open Sync Center", "Abrir Centro de sincronizacion", "Apri Centro sincronizzazione", "打开同步中心"),
            new TranslationEntry("sync.center.title", "Sync Center", "Centro de sincronizacion", "Centro sincronizzazione", "同步中心"),
            new TranslationEntry("sync.center.subtitle", "Incremental catalog status, queued operations and safe recovery actions.", "Estado incremental del catalogo, operaciones en cola y acciones seguras de recuperacion.", "Stato incrementale del catalogo, operazioni in coda e azioni di ripristino sicure.", "查看增量目录状态、排队操作和安全恢复操作。"),
            new TranslationEntry("sync.center.status", "Synchronization status", "Estado de sincronizacion", "Stato sincronizzazione", "同步状态"),
            new TranslationEntry("sync.center.operationProgress", "Synchronization operation in progress", "Operacion de sincronizacion en curso", "Operazione di sincronizzazione in corso", "同步操作正在进行"),
            new TranslationEntry("sync.center.operationStatus", "Synchronization operation result", "Resultado de la operacion de sincronizacion", "Esito operazione di sincronizzazione", "同步操作结果"),
            new TranslationEntry("sync.center.lastUpdated", "Updated: {0}", "Actualizado: {0}", "Aggiornato: {0}", "更新时间：{0}"),
            new TranslationEntry("sync.center.catalog", "Catalog", "Catalogo", "Catalogo", "目录"),
            new TranslationEntry("sync.center.sales", "Sales", "Ventas", "Vendite", "销售"),
            new TranslationEntry("sync.center.imports", "Catalog imports", "Importaciones de catalogo", "Import catalogo", "目录导入"),
            new TranslationEntry("sync.center.articleChanges", "Article changes", "Cambios de articulos", "Modifiche articoli", "商品变更"),
            new TranslationEntry("sync.center.productImages", "Product images", "Imagenes de productos", "Immagini prodotto", "商品图片"),
            new TranslationEntry("sync.center.drainState", "Due now: {0} | Next retry: {1}", "Pendientes ahora: {0} | Proximo reintento: {1}", "Dovuti ora: {0} | Prossimo tentativo: {1}", "当前到期：{0} | 下次重试：{1}"),
            new TranslationEntry("sync.center.drainStateNoRetry", "Due now: {0} | No retry scheduled", "Pendientes ahora: {0} | Sin reintento programado", "Dovuti ora: {0} | Nessun tentativo programmato", "当前到期：{0} | 未安排重试"),
            new TranslationEntry("sync.center.waitingForCatalog", "Waiting for catalog: {0}", "Esperando el catalogo: {0}", "In attesa del catalogo: {0}", "等待目录：{0}"),
            new TranslationEntry("sync.center.partial", "Partial - resume available", "Parcial - reanudacion disponible", "Parziale - ripresa disponibile", "部分完成 - 可继续"),
            new TranslationEntry("sync.center.complete", "Checkpoint complete", "Checkpoint completo", "Checkpoint completo", "检查点已完成"),
            new TranslationEntry("sync.center.attention", "Requires attention", "Requiere atencion", "Richiede attenzione", "需要注意"),
            new TranslationEntry("sync.center.mode", "Mode", "Modo", "Modalita", "模式"),
            new TranslationEntry("sync.center.trigger", "Trigger", "Disparador", "Trigger", "触发器"),
            new TranslationEntry("sync.center.lastSuccess", "Last success", "Ultimo exito", "Ultimo successo", "最近成功"),
            new TranslationEntry("sync.center.cursorFingerprint", "Cursor fingerprint", "Huella del cursor", "Impronta cursore", "游标指纹"),
            new TranslationEntry("sync.center.pagesRowsDuration", "Pages: {0} | Rows: {1} | Duration: {2} ms", "Paginas: {0} | Filas: {1} | Duracion: {2} ms", "Pagine: {0} | Righe: {1} | Durata: {2} ms", "页数：{0} | 行数：{1} | 耗时：{2} 毫秒"),
            new TranslationEntry("sync.center.fullRatio", "Full-run ratio: {0}%", "Proporcion de ejecuciones completas: {0}%", "Rapporto esecuzioni Full: {0}%", "完整运行占比：{0}%"),
            new TranslationEntry("sync.center.observedRevision", "Observed revision fingerprint", "Huella de revision observada", "Impronta revisione osservata", "已观察版本指纹"),
            new TranslationEntry("sync.center.committedRevision", "Committed revision fingerprint", "Huella de revision confirmada", "Impronta revisione confermata", "已提交版本指纹"),
            new TranslationEntry("sync.center.revisionStatus", "Revision status", "Estado de revision", "Stato revisione", "版本状态"),
            new TranslationEntry("sync.center.revision.match", "matching", "coincidente", "coincidente", "匹配"),
            new TranslationEntry("sync.center.revision.mismatch", "changes available", "cambios disponibles", "modifiche disponibili", "有可用更改"),
            new TranslationEntry("sync.center.revision.unknown", "unknown", "desconocido", "sconosciuto", "未知"),
            new TranslationEntry("sync.center.fullReason", "Last Full reason", "Ultimo motivo Full", "Ultimo motivo Full", "最近完整同步原因"),
            new TranslationEntry("sync.center.lastAck", "Last acknowledgement", "Ultimo acuse", "Ultimo ACK", "最近确认"),
            new TranslationEntry("sync.center.fieldValue", "{0}: {1}", "{0}: {1}", "{0}: {1}", "{0}：{1}"),
            new TranslationEntry("sync.center.queueCounts", "Pending: {0} | Retry: {1} | Blocked: {2} | In progress: {3}", "Pendientes: {0} | Reintentos: {1} | Bloqueados: {2} | En curso: {3}", "In attesa: {0} | Retry: {1} | Bloccati: {2} | In corso: {3}", "待处理：{0} | 重试：{1} | 已阻塞：{2} | 进行中：{3}"),
            new TranslationEntry("sync.center.syncNow", "Sync now", "Sincronizar ahora", "Sincronizza ora", "立即同步"),
            new TranslationEntry("sync.center.retryCheckpoint", "Resume checkpoint", "Reanudar checkpoint", "Riprendi checkpoint", "继续检查点"),
            new TranslationEntry("sync.center.fullRepair", "Full repair", "Reparacion completa", "Riparazione Full", "完整修复"),
            new TranslationEntry("sync.center.copyDiagnostics", "Copy safe diagnostics", "Copiar diagnostico seguro", "Copia diagnostica sicura", "复制安全诊断"),
            new TranslationEntry("sync.center.repairConfirm", "Reason: {0}\n\nDownload the complete authoritative catalog and replace local catalog state? The window cannot be closed until fencing and verification complete.", "Motivo: {0}\n\nDescargar el catalogo oficial completo y reemplazar el estado local? La ventana no se puede cerrar hasta completar el control y la verificacion.", "Motivo: {0}\n\nScaricare il catalogo autorevole completo e sostituire lo stato locale? La finestra non potra essere chiusa fino al completamento di fencing e verifica.", "原因：{0}\n\n下载完整权威目录并替换本地目录状态？在隔离与验证完成前无法关闭窗口。"),
            new TranslationEntry("sync.center.repairPermissionMessage", "Full catalog repair requires database maintenance permission.", "La reparacion completa del catalogo requiere permiso de mantenimiento de base de datos.", "La riparazione Full del catalogo richiede il permesso di manutenzione database.", "完整目录修复需要数据库维护权限。"),
            new TranslationEntry("sync.center.operationStarted", "Synchronization started...", "Sincronizacion iniciada...", "Sincronizzazione avviata...", "同步已开始……"),
            new TranslationEntry("sync.center.operationCompleted", "Completed: {0} page(s), {1} row(s) ({2}).", "Completado: {0} pagina(s), {1} fila(s) ({2}).", "Completata: {0} pagina/e, {1} riga/he ({2}).", "已完成：{0} 页，{1} 行（{2}）。"),
            new TranslationEntry("sync.center.operationFailed", "Synchronization did not complete ({0}).", "La sincronizacion no se completo ({0}).", "Sincronizzazione non completata ({0}).", "同步未完成（{0}）。"),
            new TranslationEntry("sync.center.operationCancelled", "Synchronization cancelled; the saved checkpoint was preserved.", "Sincronizacion cancelada; se conservo el checkpoint guardado.", "Sincronizzazione annullata; il checkpoint salvato e stato preservato.", "同步已取消；已保留保存的检查点。"),
            new TranslationEntry("sync.center.closeBlocked", "Full repair is in progress. Wait for fencing and verification to complete.", "La reparacion completa esta en curso. Espera que terminen el control y la verificacion.", "Riparazione Full in corso. Attendere il completamento di fencing e verifica.", "完整修复正在进行。请等待隔离与验证完成。"),
            new TranslationEntry("sync.center.diagnosticsCopied", "Safe diagnostics copied.", "Diagnostico seguro copiado.", "Diagnostica sicura copiata.", "已复制安全诊断。"),
            new TranslationEntry("sync.center.diagnosticsCopyFailed", "Safe diagnostics could not be copied.", "No se pudo copiar el diagnostico seguro.", "Impossibile copiare la diagnostica sicura.", "无法复制安全诊断。"),

            new TranslationEntry("settings.language", "Language", "Idioma", "Lingua", "语言"),
            new TranslationEntry("settings.languageDialogHelp", "Choose the app language for this POS.", "Elige el idioma de la app para este POS.", "Scegli la lingua dell'app per questo POS.", "选择此 POS 的应用语言。"),
            new TranslationEntry("settings.languageSaved", "Language saved.", "Idioma guardado.", "Lingua salvata.", "语言已保存。"),
            new TranslationEntry("settings.languageSaveError", "Language could not be saved.", "No se pudo guardar el idioma.", "Impossibile salvare la lingua.", "无法保存语言。"),
            new TranslationEntry("settings.openLogError", "Error opening settings. Check the application log.", "Error abriendo configuracion. Revisa el log de la aplicacion.", "Errore apertura impostazioni. Controlla il log applicativo.", "打开设置错误。请检查应用日志。"),
            new TranslationEntry("supplierExcelImport.title", "Supplier Excel import", "Importar Excel proveedor", "Import Excel fornitore", "供应商 Excel 导入"),
            new TranslationEntry("supplierExcelImport.completed", "Supplier Excel import completed. Catalog updated.", "Import Excel proveedor completado. Catalogo actualizado.", "Import Excel fornitore completato. Catalogo aggiornato.", "供应商 Excel 导入完成。目录已更新。"),
            new TranslationEntry("supplierExcelImport.cancelled", "Supplier Excel import cancelled.", "Import Excel proveedor cancelado.", "Import Excel fornitore annullato.", "供应商 Excel 导入已取消。"),
            new TranslationEntry("supplierExcelImport.failed", "Supplier Excel import failed: {0}", "Import Excel proveedor fallido: {0}", "Import Excel fornitore fallito: {0}", "供应商 Excel 导入失败：{0}"),
            new TranslationEntry("supplierExcelImport.stepChooseFile", "1. Choose file", "1. Elegir archivo", "1. Scegli file", "1. 选择文件"),
            new TranslationEntry("supplierExcelImport.stepAnalyzeColumns", "2. Analyze columns", "2. Analizar columnas", "2. Analizza colonne", "2. 分析列"),
            new TranslationEntry("supplierExcelImport.stepFixRows", "3. Fix rows", "3. Corregir filas", "3. Correggi righe", "3. 修正行"),
            new TranslationEntry("supplierExcelImport.stepVerifySync", "4. Verify Sync DB", "4. Verificar Sync DB", "4. Verifica Sync DB", "4. 验证同步数据库"),
            new TranslationEntry("supplierExcelImport.chooseFilePrompt", "Choose the supplier Excel file (.xls/.xlsx).", "Elige el archivo Excel del proveedor (.xls/.xlsx).", "Scegli il file Excel del fornitore (.xls/.xlsx).", "选择供应商 Excel 文件（.xls/.xlsx）。"),
            new TranslationEntry("supplierExcelImport.chooseExcelButton", "Choose supplier Excel", "Elegir Excel proveedor", "Scegli Excel fornitore", "选择供应商 Excel"),
            new TranslationEntry("supplierExcelImport.flowHelp", "The existing ProductDb/CSV flow stays separate. This wizard uses Android keys: barcode, productName, itemNumber, purchasePrice, retailPrice, quantity, supplier, category, secondProductName.", "El flujo ProductDb/CSV existente queda separado. Este asistente usa claves Android: barcode, productName, itemNumber, purchasePrice, retailPrice, quantity, supplier, category, secondProductName.", "Il flusso ProductDb/CSV esistente resta separato. Questo wizard usa le chiavi Android: barcode, productName, itemNumber, purchasePrice, retailPrice, quantity, supplier, category, secondProductName.", "现有 ProductDb/CSV 流程保持分离。此向导使用 Android 键：barcode、productName、itemNumber、purchasePrice、retailPrice、quantity、supplier、category、secondProductName。"),
            new TranslationEntry("supplierExcelImport.requiredColumnsHelp", "Required: barcode, productName, secondProductName or itemNumber, purchasePrice. Disable wrong columns or fix the Android key, then press Analyze to recalculate.", "Requeridos: barcode, productName, secondProductName o itemNumber, purchasePrice. Deshabilita columnas incorrectas o corrige la clave Android y presiona Analizar.", "Richiesti: barcode, productName, secondProductName o itemNumber, purchasePrice. Disabilita colonne errate o correggi la chiave Android, poi premi Analizza per ricalcolare.", "必填：barcode、productName、secondProductName 或 itemNumber、purchasePrice。禁用错误列或修正 Android 键，然后点击分析重新计算。"),
            new TranslationEntry("supplierExcelImport.columnEnabled", "enabled", "habilitada", "enabled", "启用"),
            new TranslationEntry("supplierExcelImport.columnOriginalName", "originalColumnName", "originalColumnName", "originalColumnName", "原始列名"),
            new TranslationEntry("supplierExcelImport.columnCanonicalKey", "canonicalKey", "canonicalKey", "canonicalKey", "规范键"),
            new TranslationEntry("supplierExcelImport.columnHeaderSource", "headerSource", "headerSource", "headerSource", "表头来源"),
            new TranslationEntry("supplierExcelImport.columnConfidence", "confidence", "confidence", "confidence", "置信度"),
            new TranslationEntry("supplierExcelImport.columnSampleValues", "sampleValues", "sampleValues", "sampleValues", "示例值"),
            new TranslationEntry("supplierExcelImport.warnings", "Warnings", "Advertencias", "Warning", "警告"),
            new TranslationEntry("supplierExcelImport.errors", "Errors", "Errores", "Errori", "错误"),
            new TranslationEntry("supplierExcelImport.retailPriceWarning", "Rows with purchasePrice but empty retailPrice do not overwrite retail price. Fill retailPrice to confirm the change.", "Las filas con purchasePrice y retailPrice vacio no sobrescriben el precio venta. Completa retailPrice para confirmar el cambio.", "Attenzione: righe con purchasePrice ma retailPrice vuoto non sovrascrivono il prezzo vendita. Compila retailPrice per confermare il cambio.", "有 purchasePrice 但 retailPrice 为空的行不会覆盖销售价。填写 retailPrice 以确认更改。"),
            new TranslationEntry("supplierExcelImport.barcodeWarning", "Rows without barcode: type barcode in the barcode column or select Skip to ignore the row.", "Filas sin barcode: escribe el barcode en la columna barcode o selecciona Skip para ignorar la fila.", "Righe senza barcode: digita il barcode nella colonna barcode oppure seleziona Skip per ignorare la riga.", "无 barcode 的行：在 barcode 列输入条码，或选择 Skip 忽略该行。"),
            new TranslationEntry("supplierExcelImport.identityWarning", "New products without productName, secondProductName or itemNumber: fill one of the columns or select Skip.", "Productos nuevos sin productName, secondProductName o itemNumber: completa una columna o selecciona Skip.", "Nuovi prodotti senza productName, secondProductName o itemNumber: compila una delle colonne oppure seleziona Skip.", "新商品缺少 productName、secondProductName 或 itemNumber：填写其中一列或选择 Skip。"),
            new TranslationEntry("supplierExcelImport.invalidNumberWarning", "Invalid prices or quantities: fix purchasePrice, retailPrice or quantity before applying.", "Precios o cantidades invalidos: corrige purchasePrice, retailPrice o quantity antes de aplicar.", "Prezzi o quantita non validi: correggi purchasePrice, retailPrice o quantity prima di applicare.", "价格或数量无效：应用前请修正 purchasePrice、retailPrice 或 quantity。"),
            new TranslationEntry("supplierExcelImport.markupTitle", "Calculate retail price from purchase price", "Calcular precio venta desde precio compra", "Calcola prezzo vendita da prezzo acquisto", "根据进价计算销售价"),
            new TranslationEntry("supplierExcelImport.markupPercent", "Markup %", "Margen %", "Markup %", "加价 %"),
            new TranslationEntry("supplierExcelImport.roundTo", "Round to", "Redondear a", "Arrotonda a", "取整到"),
            new TranslationEntry("supplierExcelImport.onlyEmptyRetailPrice", "Only empty retailPrice", "Solo retailPrice vacios", "Solo retailPrice vuoti", "仅空 retailPrice"),
            new TranslationEntry("supplierExcelImport.applyMarkup", "Apply calculation", "Aplicar calculo", "Applica calcolo", "应用计算"),
            new TranslationEntry("supplierExcelImport.fieldSkip", "Skip", "Skip", "Skip", "跳过"),
            new TranslationEntry("supplierExcelImport.fieldBarcode", "barcode", "barcode", "barcode", "条码"),
            new TranslationEntry("supplierExcelImport.fieldItemNumber", "itemNumber", "itemNumber", "itemNumber", "货号"),
            new TranslationEntry("supplierExcelImport.fieldProductName", "productName", "productName", "productName", "商品名称"),
            new TranslationEntry("supplierExcelImport.fieldSecondProductName", "secondProductName", "secondProductName", "secondProductName", "第二商品名"),
            new TranslationEntry("supplierExcelImport.fieldPurchasePrice", "purchasePrice", "purchasePrice", "purchasePrice", "进价"),
            new TranslationEntry("supplierExcelImport.fieldRetailPrice", "retailPrice", "retailPrice", "retailPrice", "销售价"),
            new TranslationEntry("supplierExcelImport.fieldQuantity", "quantity", "quantity", "quantity", "数量"),
            new TranslationEntry("supplierExcelImport.fieldSupplier", "supplier", "supplier", "supplier", "供应商"),
            new TranslationEntry("supplierExcelImport.fieldCategory", "category", "category", "category", "类别"),
            new TranslationEntry("supplierExcelImport.fieldRow", "row", "fila", "row", "行"),
            new TranslationEntry("supplierExcelImport.fieldOriginalRow", "original row", "fila original", "original row", "原始行"),
            new TranslationEntry("supplierExcelImport.fieldBeforeProductName", "before productName", "antes productName", "before productName", "更改前 productName"),
            new TranslationEntry("supplierExcelImport.fieldAfterProductName", "after productName", "despues productName", "after productName", "更改后 productName"),
            new TranslationEntry("supplierExcelImport.fieldAfterSecondProductName", "after secondProductName", "despues secondProductName", "after secondProductName", "更改后 secondProductName"),
            new TranslationEntry("supplierExcelImport.fieldBeforeRetailPrice", "before retailPrice", "antes retailPrice", "before retailPrice", "更改前 retailPrice"),
            new TranslationEntry("supplierExcelImport.fieldAfterRetailPrice", "after retailPrice", "despues retailPrice", "after retailPrice", "更改后 retailPrice"),
            new TranslationEntry("supplierExcelImport.fieldDiff", "diff", "diff", "diff", "差异"),
            new TranslationEntry("supplierExcelImport.syncPreviewStale", "Sync DB preview is not updated: go back to Step 3 and press Recalculate Sync DB.", "Preview Sync DB no actualizado: vuelve al Paso 3 y presiona Recalcular Sync DB.", "Sync DB preview non aggiornato: torna allo Step 3 e premi Ricalcola Sync DB.", "同步数据库预览未更新：返回第 3 步并点击重新计算 Sync DB。"),
            new TranslationEntry("supplierExcelImport.verifySyncDatabase", "Verify Sync Database", "Verificar Sync Database", "Verifica Sync Database", "验证同步数据库"),
            new TranslationEntry("supplierExcelImport.verifySyncHelp", "Confirm local changes. After apply, changed products enter the pending Admin Web queue.", "Confirma los cambios locales. Despues de aplicar, los productos modificados entran en la cola pending de Admin Web.", "Conferma le modifiche locali. Dopo l'applicazione, i prodotti modificati entrano nella coda Admin Web pending.", "确认本地更改。应用后，已修改商品会进入 Admin Web 待处理队列。"),
            new TranslationEntry("supplierExcelImport.search", "Search", "Buscar", "Cerca", "搜索"),
            new TranslationEntry("supplierExcelImport.tabNew", "New", "Nuevos", "Nuovi", "新增"),
            new TranslationEntry("supplierExcelImport.tabUpdates", "Updates", "Actualizaciones", "Aggiornamenti", "更新"),
            new TranslationEntry("supplierExcelImport.tabNoChanges", "No changes", "Sin cambios", "Senza modifiche", "无更改"),
            new TranslationEntry("supplierExcelImport.tabSkipped", "Skipped", "Omitidos", "Skippati", "已跳过"),
            new TranslationEntry("supplierExcelImport.back", "Back", "Atras", "Indietro", "返回"),
            new TranslationEntry("supplierExcelImport.analyze", "Analyze", "Analizar", "Analizza", "分析"),
            new TranslationEntry("supplierExcelImport.next", "Next", "Siguiente", "Avanti", "下一步"),
            new TranslationEntry("supplierExcelImport.continueSyncDb", "Continue to Sync DB", "Continuar a Sync DB", "Continua a Sync DB", "继续到 Sync DB"),
            new TranslationEntry("supplierExcelImport.confirmApply", "Confirm and apply", "Confirmar y aplicar", "Conferma e applica", "确认并应用"),
            new TranslationEntry("supplierExcelImport.sheetDetected", "Detected sheet:", "Hoja detectada:", "Foglio rilevato:", "检测到的工作表："),
            new TranslationEntry("supplierExcelImport.sheet", "Sheet:", "Hoja:", "Foglio:", "工作表："),
            new TranslationEntry("supplierExcelImport.statusChooseFile", "Choose a supplier Excel file.", "Elige un archivo Excel del proveedor.", "Scegli un file Excel fornitore.", "请选择供应商 Excel 文件。"),
            new TranslationEntry("supplierExcelImport.statusFileSelected", "Selected file: {0}", "Archivo seleccionado: {0}", "File selezionato: {0}", "已选择文件：{0}"),
            new TranslationEntry("supplierExcelImport.statusSelectFileFirst", "Choose an .xls or .xlsx file first.", "Elige primero un archivo .xls o .xlsx.", "Scegli prima un file .xls o .xlsx.", "请先选择 .xls 或 .xlsx 文件。"),
            new TranslationEntry("supplierExcelImport.statusAnalyzing", "Analyzing supplier Excel...", "Analizando Excel del proveedor...", "Analisi Excel fornitore in corso...", "正在分析供应商 Excel..."),
            new TranslationEntry("supplierExcelImport.statusCancellationRequested", "Cancelling analysis...", "Cancelando el analisis...", "Annullamento analisi in corso...", "正在取消分析..."),
            new TranslationEntry("supplierExcelImport.statusAnalysisCancelled", "Analysis cancelled. You can choose another file.", "Analisis cancelado. Puedes elegir otro archivo.", "Analisi annullata. Puoi scegliere un altro file.", "分析已取消。你可以选择其他文件。"),
            new TranslationEntry("supplierExcelImport.statusAnalysisComplete", "Analysis complete. Sheet: {0}. Review columns, warnings, and errors.", "Analisis completado. Hoja: {0}. Revisa columnas, advertencias y errores.", "Analisi completata. Foglio: {0}. Verifica colonne, warning ed errori.", "分析完成。工作表：{0}。请检查列、警告和错误。"),
            new TranslationEntry("supplierExcelImport.statusAnalyzeError", "Analysis error: {0}", "Error de analisis: {0}", "Errore analisi: {0}", "分析错误：{0}"),
            new TranslationEntry("supplierExcelImport.errorFileTooLarge", "The file is too large for the 32-bit import process.", "El archivo es demasiado grande para el proceso de importacion de 32 bits.", "Il file e troppo grande per il processo di import a 32 bit.", "文件过大，无法在 32 位导入进程中处理。"),
            new TranslationEntry("supplierExcelImport.errorRowLimit", "The first worksheet has too many rows.", "La primera hoja tiene demasiadas filas.", "Il primo foglio contiene troppe righe.", "第一个工作表的行数过多。"),
            new TranslationEntry("supplierExcelImport.errorColumnLimit", "The first worksheet has too many columns.", "La primera hoja tiene demasiadas columnas.", "Il primo foglio contiene troppe colonne.", "第一个工作表的列数过多。"),
            new TranslationEntry("supplierExcelImport.errorCellLimit", "The first worksheet contains too many cells or too much text.", "La primera hoja contiene demasiadas celdas o demasiado texto.", "Il primo foglio contiene troppe celle o troppo testo.", "第一个工作表包含过多单元格或文本。"),
            new TranslationEntry("supplierExcelImport.errorCellText", "A worksheet cell contains too much text.", "Una celda contiene demasiado texto.", "Una cella contiene troppo testo.", "工作表中的某个单元格文本过长。"),
            new TranslationEntry("supplierExcelImport.errorCorruptOrUnsupported", "The file is corrupt or is not a supported Excel workbook.", "El archivo esta danado o no es un libro Excel compatible.", "Il file e danneggiato o non e un file Excel supportato.", "文件已损坏或不是受支持的 Excel 工作簿。"),
            new TranslationEntry("supplierExcelImport.errorGeneric", "The file could not be analyzed. Check the file and try again.", "No se pudo analizar el archivo. Comprueba el archivo e intentalo de nuevo.", "Impossibile analizzare il file. Controlla il file e riprova.", "无法分析文件。请检查文件后重试。"),
            new TranslationEntry("supplierExcelImport.recalculateBeforeApply", "Recalculate Sync DB before applying.", "Vuelve a calcular Sync DB antes de aplicar.", "Ricalcola Sync DB prima di applicare.", "应用前请重新计算 Sync DB。"),
            new TranslationEntry("supplierExcelImport.previewHasErrors", "The Sync DB preview has errors. Fix them before applying.", "La vista previa de Sync DB tiene errores. Corrigelos antes de aplicar.", "Errori nel Sync DB preview: correggi prima di applicare.", "Sync DB 预览存在错误。请修正后再应用。"),
            new TranslationEntry("supplierExcelImport.statusApplying", "Applying supplier import...", "Aplicando importacion del proveedor...", "Applicazione import fornitore in corso...", "正在应用供应商导入..."),
            new TranslationEntry("supplierExcelImport.mapBarcodeBeforeContinue", "Map a real barcode column before continuing.", "Asigna una columna de barcode real antes de continuar.", "Mappa una colonna barcode reale prima di proseguire.", "继续前请映射真实的条码列。"),
            new TranslationEntry("supplierExcelImport.statusCalculatingSync", "Calculating Sync DB...", "Calculando Sync DB...", "Calcolo Sync DB in corso...", "正在计算 Sync DB..."),
            new TranslationEntry("supplierExcelImport.statusSyncReady", "Sync DB calculated. Review new, updated, unchanged, and skipped rows before applying.", "Sync DB calculado. Revisa filas nuevas, actualizadas, sin cambios y omitidas antes de aplicar.", "Sync DB calcolato. Verifica nuovi, aggiornamenti, senza modifiche e skippati prima di applicare.", "Sync DB 已计算。应用前请检查新增、更新、未更改和跳过的行。"),
            new TranslationEntry("supplierExcelImport.statusSyncReadyWithErrors", "Sync DB calculated with errors. Return to Step 3 and fix them.", "Sync DB calculado con errores. Vuelve al Paso 3 y corrigelos.", "Sync DB calcolato con errori: torna allo Step 3 e correggi.", "Sync DB 计算完成但存在错误。请返回第 3 步修正。"),
            new TranslationEntry("supplierExcelImport.statusSyncError", "Sync DB error: {0}", "Error de Sync DB: {0}", "Errore Sync DB: {0}", "Sync DB 错误：{0}"),
            new TranslationEntry("supplierExcelImport.stepCurrent", "Current step", "Paso actual", "Step corrente", "当前步骤"),
            new TranslationEntry("supplierExcelImport.busyHelp", "Wait for the current operation to finish. File analysis can be cancelled safely.", "Espera a que termine la operacion actual. El analisis del archivo se puede cancelar de forma segura.", "Attendi il completamento dell'operazione. L'analisi del file puo essere annullata in sicurezza.", "请等待当前操作完成。文件分析可以安全取消。"),
            new TranslationEntry("supplierExcelImport.issueMessage", "Message", "Mensaje", "Messaggio", "消息"),
            new TranslationEntry("supplierExcelImport.issueRows", "Rows", "Filas", "Righe", "行"),
            new TranslationEntry("supplierExcelImport.issueMissingBarcodeColumn", "Required barcode column is missing. Map a real barcode column, then analyze again.", "Falta la columna de codigo de barras obligatoria. Asigna una columna real y vuelve a analizar.", "Manca la colonna barcode obbligatoria. Mappa una colonna barcode reale, poi analizza di nuovo.", "缺少必需的条码列。请映射真实条码列，然后重新分析。"),
            new TranslationEntry("supplierExcelImport.issueMissingBarcode", "Barcode is missing. Enter it in Step 3 or select Skip for this row.", "Falta el codigo de barras. Ingresalo en el Paso 3 o selecciona Omitir para esta fila.", "Barcode mancante. Inseriscilo nello Step 3 oppure seleziona Skip per questa riga.", "缺少条码。请在第 3 步输入，或为此行选择跳过。"),
            new TranslationEntry("supplierExcelImport.issueDuplicateBarcode", "Duplicate barcode: the last occurrence will be used.", "Codigo de barras duplicado: se usara la ultima aparicion.", "Barcode duplicato: verra usata l'ultima occorrenza.", "条码重复：将使用最后一次出现的记录。"),
            new TranslationEntry("supplierExcelImport.issueDuplicateBarcodeFinal", "Duplicate barcode in final review: the last occurrence will be used.", "Codigo de barras duplicado en la revision final: se usara la ultima aparicion.", "Barcode duplicato nella revisione finale: verra usata l'ultima occorrenza.", "最终复核中条码重复：将使用最后一次出现的记录。"),
            new TranslationEntry("supplierExcelImport.issueRetailPriceEmpty", "Retail price is empty and will not overwrite the current value until you confirm it.", "El precio de venta esta vacio y no reemplazara el valor actual hasta que lo confirmes.", "Il prezzo vendita e vuoto e non sovrascrivera il valore attuale finche non lo confermi.", "销售价为空；确认前不会覆盖当前值。"),
            new TranslationEntry("supplierExcelImport.issueNewIdentityMissing", "New product needs a name, second name, or item number. Complete one field or select Skip.", "El producto nuevo necesita nombre, segundo nombre o numero de articulo. Completa un campo o selecciona Omitir.", "Il nuovo prodotto richiede nome, secondo nome o codice articolo. Compila un campo oppure seleziona Skip.", "新商品需要名称、第二名称或货号。请填写一项或选择跳过。"),
            new TranslationEntry("supplierExcelImport.issueNewRetailPriceMissing", "New product needs a retail price before it can be applied.", "El producto nuevo necesita un precio de venta antes de aplicarlo.", "Il nuovo prodotto richiede un prezzo vendita prima dell'applicazione.", "新商品在应用前需要销售价。"),
            new TranslationEntry("supplierExcelImport.issueRetailPricePreserved", "Retail price is empty, so Sync DB will keep the existing retail price.", "El precio de venta esta vacio; Sync DB mantendra el precio actual.", "Il prezzo vendita e vuoto: Sync DB manterra il prezzo esistente.", "销售价为空，因此 Sync DB 将保留现有销售价。"),
            new TranslationEntry("supplierExcelImport.issueInvalidNumber", "Invalid number in {0}. Correct the value before applying.", "Numero no valido en {0}. Corrige el valor antes de aplicar.", "Numero non valido in {0}. Correggi il valore prima di applicare.", "{0} 中的数值无效。请在应用前修正。"),
            new TranslationEntry("supplierExcelImport.issueGeneric", "This row could not be validated. Review its values before applying.", "No se pudo validar esta fila. Revisa sus valores antes de aplicar.", "Impossibile validare questa riga. Verifica i valori prima dell'applicazione.", "无法验证此行。请在应用前检查其值。"),
            new TranslationEntry("supplierExcelImport.resultTitle", "Supplier Excel import completed", "Importacion Excel del proveedor completada", "Import Excel fornitore completato", "供应商 Excel 导入完成"),
            new TranslationEntry("supplierExcelImport.resultMode", "Mode: {0}", "Modo: {0}", "Modalita: {0}", "模式：{0}"),
            new TranslationEntry("supplierExcelImport.resultModeApply", "Apply", "Aplicar", "Applica", "应用"),
            new TranslationEntry("supplierExcelImport.resultModeDryRun", "Dry run", "Simulacion", "Simulazione", "试运行"),
            new TranslationEntry("supplierExcelImport.resultBackup", "Safety backup: {0}", "Backup de seguridad: {0}", "Backup di sicurezza: {0}", "安全备份：{0}"),
            new TranslationEntry("supplierExcelImport.resultInserted", "Inserted: {0}", "Insertados: {0}", "Inseriti: {0}", "已新增：{0}"),
            new TranslationEntry("supplierExcelImport.resultUpdated", "Updated: {0}", "Actualizados: {0}", "Aggiornati: {0}", "已更新：{0}"),
            new TranslationEntry("supplierExcelImport.resultNoChange", "No change: {0}", "Sin cambios: {0}", "Senza modifiche: {0}", "无更改：{0}"),
            new TranslationEntry("supplierExcelImport.resultSkipped", "Skipped: {0}", "Omitidos: {0}", "Skippati: {0}", "已跳过：{0}"),
            new TranslationEntry("supplierExcelImport.resultWarnings", "Warnings: {0}", "Advertencias: {0}", "Warning: {0}", "警告：{0}"),
            new TranslationEntry("supplierExcelImport.resultErrors", "Errors: {0}", "Errores: {0}", "Errori: {0}", "错误：{0}"),
            new TranslationEntry("supplierExcelImport.resultCreatedGroups", "Suppliers / categories created: {0} / {1}", "Proveedores / categorias creados: {0} / {1}", "Fornitori / categorie creati: {0} / {1}", "已创建供应商 / 分类：{0} / {1}"),
            new TranslationEntry("supplierExcelImport.resultPriceHistory", "Price history entries: {0}", "Registros de historial de precios: {0}", "Voci storico prezzi: {0}", "价格历史记录：{0}"),
            new TranslationEntry("supplierExcelImport.resultChangedProducts", "Changed products: {0}", "Productos modificados: {0}", "Prodotti modificati: {0}", "已更改商品：{0}"),
            new TranslationEntry("supplierExcelImport.resultOutboxPending", "Admin Web queue: pending #{0}", "Cola Admin Web: pendiente #{0}", "Coda Admin Web: pending #{0}", "Admin Web 队列：待处理 #{0}"),
            new TranslationEntry("supplierExcelImport.resultOutboxNotQueued", "Admin Web queue: no changes to send", "Cola Admin Web: sin cambios para enviar", "Coda Admin Web: nessuna modifica da inviare", "Admin Web 队列：没有要发送的更改"),
            new TranslationEntry("supplierExcelImport.applyFailedFriendly", "The import was not applied. Review Step 4 and try again; details are in the application log.", "La importacion no se aplico. Revisa el Paso 4 e intentalo nuevamente; los detalles estan en el log.", "L'import non e stato applicato. Verifica lo Step 4 e riprova; i dettagli sono nel log applicativo.", "导入未应用。请检查第 4 步后重试；详细信息见应用日志。"),
            new TranslationEntry("supplierExcelImport.invalidMarkup", "The markup percentage is invalid.", "El porcentaje de margen no es valido.", "Markup percent non valido.", "加价百分比无效。"),
            new TranslationEntry("supplierExcelImport.markupApplied", "Retail price calculated for {0} rows.", "Precio de venta calculado para {0} filas.", "Prezzo vendita calcolato per {0} righe.", "已为 {0} 行计算销售价。"),
            new TranslationEntry("supplierExcelImport.headerDetected", "Header detected at row {0}", "Encabezado detectado en la fila {0}", "Header rilevato alla riga {0}", "在第 {0} 行检测到表头"),
            new TranslationEntry("supplierExcelImport.headerGenerated", "Generated header: no header was detected in the file", "Encabezado generado: no se detecto encabezado en el archivo", "Header generato: file senza intestazione rilevata", "已生成表头：文件中未检测到表头"),
            new TranslationEntry("supplierExcelImport.rowSummary", "Data rows: {0} | Metadata skipped: {1} | Summary rows filtered: {2}", "Filas de datos: {0} | Metadatos omitidos: {1} | Filas de resumen filtradas: {2}", "Righe dati: {0} | Metadata saltati: {1} | Righe totale filtrate: {2}", "数据行：{0} | 已跳过元数据：{1} | 已筛除汇总行：{2}"),
            new TranslationEntry("supplierExcelImport.issueSummary", "Warnings: {0} | Errors: {1}", "Advertencias: {0} | Errores: {1}", "Warning: {0} | Errori: {1}", "警告：{0} | 错误：{1}"),
            new TranslationEntry("supplierExcelImport.filePickerTitle", "Choose supplier Excel", "Elegir Excel del proveedor", "Scegli Excel fornitore", "选择供应商 Excel"),
            new TranslationEntry("supplierExcelImport.noActiveOwner", "No active window is available for the supplier Excel file picker.", "No hay una ventana activa para seleccionar el Excel del proveedor.", "Nessuna finestra owner attiva per il file picker Excel fornitore.", "没有可用于供应商 Excel 文件选择器的活动窗口。"),

            new TranslationEntry("operator.login.title", "Operator sign-in", "Acceso operador", "Accesso operatore", "操作员登录"),
            new TranslationEntry("operator.login.operator", "Operator:", "Operador:", "Operatore:", "操作员："),
            new TranslationEntry("operator.login.helper", "Select the displayed operator. The username is shown in parentheses.", "Selecciona el operador mostrado. El usuario se muestra entre parentesis.", "Seleziona l'operatore visualizzato. Lo username e mostrato tra parentesi.", "选择显示的操作员，用户名显示在括号中。"),
            new TranslationEntry("operator.login.pin", "PIN:", "PIN:", "PIN:", "PIN："),
            new TranslationEntry("operator.login.onlineConnect", "Connect POS online", "Conectar POS online", "Collega POS online", "连接 POS 在线"),
            new TranslationEntry("operator.login.noOperators", "No operators are configured. Initial setup will start.", "No hay operadores configurados. Se iniciara la configuracion inicial.", "Non esistono operatori configurati. Verra avviata la configurazione iniziale.", "未配置操作员，将启动初始设置。"),
            new TranslationEntry("operator.login.selectOperator", "Select an operator from the list.", "Selecciona un operador de la lista.", "Seleziona un operatore dalla lista.", "请从列表中选择操作员。"),
            new TranslationEntry("operator.login.sessionMissing", "Session was not initialized.", "La sesion no fue inicializada.", "Sessione non inizializzata.", "会话未初始化。"),
            new TranslationEntry("operator.login.locked", "Account temporarily locked. Try again in a few minutes.", "Cuenta temporalmente bloqueada. Intenta nuevamente en unos minutos.", "Account temporaneamente bloccato. Riprova tra qualche minuto.", "账号暂时锁定，请几分钟后重试。"),
            new TranslationEntry("operator.login.invalid", "Operator or PIN is invalid.", "Operador o PIN no validos.", "Operatore o PIN non validi.", "操作员或 PIN 无效。"),
            new TranslationEntry("operator.login.pinChangeRequired", "PIN change is required before access.", "Debes cambiar el PIN antes de acceder.", "E obbligatorio cambiare il PIN per accedere.", "必须先更改 PIN 才能访问。"),
            new TranslationEntry("operator.login.onlineLinked", "Device connected. The online session will be verified at startup.", "Dispositivo conectado. La sesion online se verificara al iniciar.", "Dispositivo collegato. La sessione online verra verificata all'avvio.", "设备已连接。在线会话将在启动时验证。"),
            new TranslationEntry("operator.switch.title", "Switch operator", "Cambiar operador", "Cambia operatore", "切换操作员"),
            new TranslationEntry("operator.switch.helper", "Enter staff code and PIN for this device.", "Ingresa codigo de staff y PIN para este dispositivo.", "Inserisci codice staff e PIN per questo dispositivo.", "输入此设备的员工代码和 PIN。"),
            new TranslationEntry("operator.switch.operator", "Operator:", "Operador:", "Operatore:", "操作员："),
            new TranslationEntry("operator.switch.staffCode", "Staff code:", "Codigo staff:", "Codice staff:", "员工代码："),
            new TranslationEntry("operator.switch.staffCodeRequired", "Enter a staff code.", "Ingresa un codigo staff.", "Inserisci un codice staff.", "请输入员工代码。"),
            new TranslationEntry("operator.switch.pinRequired", "Enter the PIN/password.", "Ingresa el PIN/contrasena.", "Inserisci PIN/password.", "请输入 PIN/密码。"),
            new TranslationEntry("operator.switch.currentOperator", "Current operator: {0} ({1})", "Operador actual: {0} ({1})", "Operatore corrente: {0} ({1})", "当前操作员：{0}（{1}）"),
            new TranslationEntry("operator.switch.noCurrentOperator", "No operator is currently signed in.", "No hay operador conectado.", "Nessun operatore connesso.", "当前没有操作员登录。"),
            new TranslationEntry("operator.switch.permissionHint", "Switch to an operator with {0}.", "Cambia a un operador con {0}.", "Passa a un operatore con {0}.", "切换到具备 {0} 的操作员。"),
            new TranslationEntry("operator.switch.notAvailableOffline", "This operator is not available on this device. Connect online with POS access first, or ask an admin/shop owner to sign in once.", "Este operador no esta disponible en este dispositivo. Conecta online con Acceso POS primero, o pide a un admin/dueno que acceda una vez.", "Questo operatore non e disponibile su questo dispositivo. Collegati online con Accesso POS prima, oppure chiedi a un admin/shop owner di accedere una volta.", "此操作员在本设备不可用。请先通过 POS 访问联网，或请管理员/店主登录一次。"),
            new TranslationEntry("operator.switch.switch", "Switch", "Cambiar", "Cambia", "切换"),
            new TranslationEntry("operator.switch.switchOperator", "Switch operator", "Cambiar operador", "Cambia operatore", "切换操作员"),
            new TranslationEntry("operator.switch.posAccess", "POS access", "Acceso POS", "Accesso POS", "POS 访问"),
            new TranslationEntry("operator.switch.posAccessHint", "Use POS access only to connect a different shop, recover the device session, or change server settings.", "Usa Acceso POS solo para conectar otro local, recuperar la sesion del dispositivo o cambiar ajustes del servidor.", "Usa Accesso POS solo per collegare un altro negozio, recuperare la sessione dispositivo o cambiare server.", "仅在连接其他店铺、恢复设备会话或更改服务器设置时使用 POS 访问。"),
            new TranslationEntry("operator.switch.noOperators", "No local operators are available. Use POS access to connect this device first.", "No hay operadores locales disponibles. Usa Acceso POS para conectar este dispositivo primero.", "Nessun operatore locale disponibile. Usa Accesso POS per collegare prima il dispositivo.", "没有可用的本地操作员。请先使用 POS 访问连接此设备。"),
            new TranslationEntry("operator.switch.noEligibleForPermission", "No local operator with {0} is available. Use POS access with an admin/shop_owner online at least once.", "No hay operador local con {0}. Usa Acceso POS con un admin/shop_owner online al menos una vez.", "Nessun operatore locale con {0} disponibile. Usa Accesso POS con admin/shop_owner online almeno una volta.", "没有具备 {0} 的本地操作员。请至少使用 admin/shop_owner 在线 POS 访问一次。"),
            new TranslationEntry("operator.switch.failed", "Operator switch failed. Try again or use POS access.", "Cambio de operador fallido. Intenta nuevamente o usa Acceso POS.", "Cambio operatore fallito. Riprova o usa Accesso POS.", "切换操作员失败。请重试或使用 POS 访问。"),

            new TranslationEntry("pos.cart.productHeader", "Product", "Producto", "Prodotto", "商品"),
            new TranslationEntry("pos.cart.quantityHeader", "Qty", "Cant.", "Q.ta", "数量"),
            new TranslationEntry("pos.cart.priceHeader", "Price", "Precio", "Prezzo", "价格"),
            new TranslationEntry("pos.cart.totalHeader", "Total", "Total", "Totale", "总计"),
            new TranslationEntry("pos.cart.editPrice", "Edit price", "Editar precio", "Modifica prezzo", "编辑价格"),
            new TranslationEntry("pos.cart.editQuantity", "Edit quantity", "Editar cantidad", "Modifica quantita", "编辑数量"),
            new TranslationEntry("pos.cart.scannerTitle", "Entry / Scanner", "Ingreso / Scanner", "Inserimento / Scanner", "输入 / 扫描"),
            new TranslationEntry("pos.cart.barcode", "Barcode", "Codigo de barras", "Codice a barre", "条码"),
            new TranslationEntry("pos.cart.discount", "Discount /", "Descuento /", "Sconto /", "折扣 /"),
            new TranslationEntry("pos.cart.changeQuantity", "Change quantity +", "Cambiar cantidad +", "Modifica quantita +", "更改数量 +"),
            new TranslationEntry("pos.cart.printLast", "Print last", "Imprimir ultima", "Stampa ultima", "打印上一张"),
            new TranslationEntry("pos.cart.refundScanReceipt", "Return (scan receipt)", "Devolucion (scan boleta)", "Reso (scan scontrino)", "退货（扫码小票）"),
            new TranslationEntry("pos.cart.refundTooltip", "Scan the receipt code: if one sale is found, return opens directly", "Escanea el codigo de boleta: si encuentra una venta, abre devolucion directamente", "Scansiona il codice scontrino: se trova 1 vendita apre il reso direttamente", "扫描小票码：若找到一笔销售，将直接打开退货"),
            new TranslationEntry("pos.cart.suspend", "Suspend", "Suspender", "Sospendi", "挂起"),
            new TranslationEntry("pos.cart.recover", "Recover", "Recuperar", "Recupera", "恢复"),
            new TranslationEntry("pos.cart.clear", "Clear", "Vaciar", "Svuota", "清空"),
            new TranslationEntry("pos.cart.itemsCountPrefix", "Items:", "Articulos:", "Articoli:", "件数："),
            new TranslationEntry("pos.cart.totalSpend", "Total spend", "Total compra", "Totale spesa", "消费总额"),
            new TranslationEntry("pos.cart.discountLabel", "Discount", "Descuento", "Sconto", "折扣"),
            new TranslationEntry("pos.cart.quantityReady", "Quantity ready: {0}", "Cantidad lista: {0}", "Quantita pronta: {0}", "数量已准备：{0}"),
            new TranslationEntry("pos.cart.emptyTitle", "Cart ready for the first item", "Carrito listo para el primer articulo", "Carrello pronto per il primo articolo", "购物车已准备好添加第一件商品"),
            new TranslationEntry("pos.cart.emptyHelp", "Scan a barcode or type it in Entry / Scanner, then press Enter.", "Escanea un codigo de barras o escribelo en Ingreso / Scanner y presiona Enter.", "Scansiona un barcode oppure digitalo in Inserimento / Scanner, quindi premi Invio.", "扫描条码，或在“输入 / 扫描”中键入条码，然后按 Enter。"),
            new TranslationEntry("pos.status.ready", "POS ready.", "POS listo.", "POS pronto.", "POS 已就绪。"),
            new TranslationEntry("pos.status.initialized", "POS initialized.", "POS inicializado.", "POS inizializzato.", "POS 已初始化。"),
            new TranslationEntry("pos.status.added", "Added: {0} x {1}", "Agregado: {0} x {1}", "Aggiunto: {0} x {1}", "已添加：{0} x {1}"),
            new TranslationEntry("pos.status.cartEmpty", "Cart is empty.", "Carrito vacio.", "Carrello vuoto.", "购物车为空。"),
            new TranslationEntry("pos.status.paymentCancelled", "Payment cancelled.", "Pago cancelado.", "Pagamento annullato.", "付款已取消。"),
            new TranslationEntry("pos.status.paymentOk", "Payment OK: {0}", "Pago OK: {0}", "Pagamento OK: {0}", "付款成功：{0}"),
            new TranslationEntry("pos.status.paymentOkCardOnly", "Payment OK: {0} (boleta not printed: card-only payment)", "Pago OK: {0} (boleta no impresa: pago solo tarjeta)", "Pagamento OK: {0} (boleta non stampata: pagamento solo carta)", "付款成功：{0}（未打印 boleta：仅银行卡付款）"),
            new TranslationEntry("pos.status.paymentOkFiscalPrintFailed", "Payment OK · {0}. Check boleta No. {1}.", "Pago correcto · {0}. Revise la boleta n.º {1}.", "Pagamento OK · {0}. Verifica la boleta n. {1}.", "付款成功 · {0}。请核对 Boleta 编号 {1}。"),
            new TranslationEntry("pos.status.paymentOkFiscalStatusSaveFailed", "Payment OK · {0}. Boleta No. {1} queued, status not saved.", "Pago correcto · {0}. Boleta n.º {1} en cola, estado sin guardar.", "Pagamento OK · {0}. Boleta n. {1} in coda, stato non salvato.", "付款成功 · {0}。Boleta 编号 {1} 已入队，状态未保存。"),
            new TranslationEntry("pos.status.paymentOkDrawerFailed", "Payment OK, but cash drawer did not open.", "Pago OK, pero no se pudo abrir la caja.", "Pagamento OK, ma apertura cassetto non riuscita.", "付款成功，但钱箱未打开。"),
            new TranslationEntry("pos.status.returnCompleted", "Return completed: {0}", "Devolucion completada: {0}", "Reso completato: {0}", "退货完成：{0}"),
            new TranslationEntry("pos.status.maxReturned", "Maximum quantity already returned.", "Cantidad maxima ya devuelta.", "Quantita massima gia resa.", "已达到最大退货数量。"),
            new TranslationEntry("pos.status.savings", "Savings {0}", "Ahorro {0}", "Risparmio {0}", "节省 {0}"),
            new TranslationEntry("pos.status.stock", "Stock: {0}", "Stock: {0}", "Stock: {0}", "库存：{0}"),

            new TranslationEntry("payment.printReceipt", "Print receipt", "Imprimir recibo", "Stampa scontrino", "打印小票"),
            new TranslationEntry("payment.nextBoletaNumber", "Next boleta number: {0}", "Proximo numero de boleta: {0}", "Prossimo numero boleta: {0}", "下一张 boleta 编号：{0}"),
            new TranslationEntry("payment.autoBoletaCashOnly", "Print boleta directly after cash payment", "Imprimir boleta directamente despues de pago en efectivo", "Stampa diretta boleta dopo pagamento in contanti", "现金付款后直接打印 boleta"),
            new TranslationEntry("payment.fiscalBoleta", "Boleta direct print", "Impresion directa de boleta", "Stampa diretta boleta", "直接打印 boleta"),
            new TranslationEntry("payment.fiscalPrintStatus", "Boleta print status", "Estado de impresion de boleta", "Stato stampa boleta", "boleta 打印状态"),
            new TranslationEntry("payment.boletaDisabled", "Printing disabled. The boleta number will be reserved without printing. Review your selection.", "Impresión desactivada. Se reservará el número de boleta sin imprimir. Revise la selección.", "Stampa disabilitata. Il numero della boleta verrà riservato senza stampa. Controlla la scelta.", "打印已禁用。将预留 Boleta 编号，但不会打印。请检查选项。"),
            new TranslationEntry("payment.receiptDisabled", "Printing disabled. The optional receipt cannot be printed. Review your selection.", "Impresión desactivada. No se puede imprimir el recibo opcional. Revise la selección.", "Stampa disabilitata. Lo scontrino facoltativo non può essere stampato. Controlla la scelta.", "打印已禁用。无法打印可选小票。请检查选项。"),
            new TranslationEntry("payment.bothDisabled", "Printing disabled for receipt and boleta. The boleta number will be reserved. Review both selections.", "Impresión desactivada para recibo y boleta. Se reservará el número de boleta. Revise ambas opciones.", "Stampa disabilitata per scontrino e boleta. Il numero della boleta verrà riservato. Controlla entrambe le scelte.", "小票和 Boleta 打印均已禁用。将预留 Boleta 编号。请检查两个选项。"),
            new TranslationEntry("printer.checkLast", "Check print", "Revisar impresión", "Verifica stampa", "检查打印"),
            new TranslationEntry("sales.checkBeforeReprint", "{0} · Check the queue and paper before reprinting.", "{0} · Revise la cola y el papel antes de reimprimir.", "{0} · Controlla la coda e la carta prima di ristampare.", "{0} · 重打前请检查队列和纸张。"),
            new TranslationEntry("payment.pending", "Pending", "Pendiente", "In attesa", "待处理"),
            new TranslationEntry("payment.quick", "Quick", "Rapidos", "Rapidi", "快捷"),
            new TranslationEntry("payment.amountClp", "Amount (CLP)", "Monto (CLP)", "Somma (CLP)", "金额 (CLP)"),
            new TranslationEntry("payment.amount", "Amount", "Monto", "Importo", "金额"),
            new TranslationEntry("payment.round", "Round", "Redondear", "Arrotonda", "取整"),
            new TranslationEntry("payment.exactAmount", "Exact amount", "Monto exacto", "Importo esatto", "精确金额"),
            new TranslationEntry("payment.allCard", "All on card (+)", "Todo en tarjeta (+)", "Tutto su carta (+)", "全部刷卡 (+)"),
            new TranslationEntry("payment.totalDue", "Total due", "Total a pagar", "Totale da pagare", "应付总额"),
            new TranslationEntry("payment.paid", "Paid", "Pagado", "Pagato", "已付"),
            new TranslationEntry("payment.changeCashOnly", "Change (cash only): {0}", "Vuelto (solo efectivo): {0}", "Resto (solo contanti): {0}", "找零（仅现金）：{0}"),
            new TranslationEntry("payment.missing", "Missing: {0}", "Falta: {0}", "Manca: {0}", "还差：{0}"),
            new TranslationEntry("payment.cardOverBalance", "Card cannot exceed the balance due. Reduce card or move the extra to cash.", "La tarjeta no puede superar el saldo a pagar. Reduce tarjeta o mueve el excedente a efectivo.", "La carta non può superare il saldo da pagare. Riduci carta o sposta l'eccedenza su contanti.", "银行卡金额不能超过应付余额。请减少刷卡金额或把超出部分转为现金。"),
            new TranslationEntry("payment.cardExcess", "Reduce card by {0}", "Reduce la tarjeta en {0}", "Riduci la carta di {0}", "刷卡金额需减少 {0}"),
            new TranslationEntry("payment.invalidAmount", "Correct the amount", "Corrige el importe", "Correggi l’importo", "请更正金额"),
            new TranslationEntry("payment.exactPaid", "Exact payment", "Pago exacto", "Importo esatto", "金额正好"),
            new TranslationEntry("payment.openDrawer", "Open cash drawer", "Abrir caja", "Apri cassa", "打开钱箱"),
            new TranslationEntry("payment.cashOnly", "cash only", "solo efectivo", "solo per contanti", "仅现金"),
            new TranslationEntry("payment.suspend", "Suspend", "Suspender", "Sospendi", "挂起"),
            new TranslationEntry("payment.confirm", "Confirm payment", "Confirmar pago", "Conferma pagamento", "确认付款"),

            new TranslationEntry("discount.title", "Discount", "Descuento", "Sconto", "折扣"),
            new TranslationEntry("discount.percent", "Percentage %", "Porcentaje %", "Percentuale %", "百分比 %"),
            new TranslationEntry("discount.amount", "Amount $", "Monto $", "Importo $", "金额 $"),
            new TranslationEntry("discount.percentHelp", "0 = remove discount · Maximum percentage: 100", "0 = quitar descuento · Porcentaje maximo: 100", "0 = rimuovi sconto · Percentuale massima: 100", "0 = 移除折扣 · 最大百分比：100"),
            new TranslationEntry("discount.invalidEntry", "Check the selected item. Enter 0–100% or a whole price from zero to the original price.", "Revise el artículo. Ingrese un porcentaje de 0 a 100 o un precio entero entre cero y el original.", "Controlla la riga. Inserisci una percentuale da 0 a 100 o un prezzo intero tra zero e il prezzo originale.", "请检查选中行。输入 0 至 100 的百分比，或从零到原价的整数价格。"),
            new TranslationEntry("discount.amountHelp", "Enter desired final unit price", "Ingresa el precio unitario final deseado", "Inserisci prezzo finale unitario desiderato", "输入期望的最终单价"),
            new TranslationEntry("discount.wholeCart", "Whole cart", "Carrito completo", "Intero carrello", "整车"),
            new TranslationEntry("discount.scopeCart", "Application: whole cart", "Aplicacion: carrito completo", "Applicazione: intero carrello", "应用：整车"),
            new TranslationEntry("discount.scopeProduct", "Application: selected product", "Aplicacion: producto seleccionado", "Applicazione: prodotto selezionato", "应用：所选商品"),
            new TranslationEntry("discount.valuePercent", "Discount (%)", "Descuento (%)", "Sconto (%)", "折扣 (%)"),
            new TranslationEntry("discount.valueAmount", "Discount ($)", "Descuento ($)", "Sconto ($)", "折扣 ($)"),

            new TranslationEntry("refund.title", "Return / Void", "Devolucion / Anulacion", "Reso / Storno", "退货 / 作废"),
            new TranslationEntry("refund.remaining", "Refundable remaining:", "Rembolsable restante:", "Rimanente rimborsabile:", "剩余可退："),
            new TranslationEntry("refund.originalTotal", "Original total:", "Total original:", "Totale originale:", "原始总计："),
            new TranslationEntry("refund.alreadyRefunded", "Already refunded:", "Ya devuelto:", "Gia rimborsato:", "已退款："),
            new TranslationEntry("refund.operationType", "Operation type", "Tipo de operacion", "Tipo operazione", "操作类型"),
            new TranslationEntry("refund.fullVoid", "Full void", "Anulacion total", "Storno totale", "全额作废"),
            new TranslationEntry("refund.fullVoidHelp", "Completely cancel the sale", "Anula completamente la venta", "Annulla completamente la vendita", "完全取消该销售"),
            new TranslationEntry("refund.partialReturn", "Partial return", "Devolucion parcial", "Reso parziale", "部分退货"),
            new TranslationEntry("refund.partialReturnHelp", "Return selected items only", "Devuelve solo algunos articulos", "Restituisci solo alcuni articoli", "只退回部分商品"),
            new TranslationEntry("refund.scanBarcode", "Scan barcode:", "Escanear codigo:", "Scansiona barcode:", "扫描条码："),
            new TranslationEntry("refund.scanTooltip", "Enter barcode and press Enter to add 1 to the return quantity", "Ingresa codigo y presiona Enter para sumar 1 a la cantidad a devolver", "Inserisci barcode e premi Invio per aggiungere 1 alla quantita da rendere", "输入条码并按 Enter，将退货数量加 1"),
            new TranslationEntry("refund.name", "Name", "Nombre", "Nome", "名称"),
            new TranslationEntry("refund.sold", "Sold", "Vendidos", "Venduti", "已售"),
            new TranslationEntry("refund.alreadyReturned", "Returned", "Ya devueltos", "Gia resi", "已退"),
            new TranslationEntry("refund.available", "Avail.", "Disp.", "Disp.", "可用"),
            new TranslationEntry("refund.unitPrice", "Unit price", "Precio unit.", "Prezzo unit.", "单价"),
            new TranslationEntry("refund.toReturn", "To return", "A devolver", "Da rendere", "待退"),
            new TranslationEntry("refund.returnTotal", "Return total", "Total devolucion", "Totale reso", "退货总计"),
            new TranslationEntry("refund.selectedRefund", "Selected refund:", "Reembolso seleccionado:", "Rimborso selezionato:", "已选退款："),
            new TranslationEntry("refund.reason", "Reason:", "Motivo:", "Motivo:", "原因："),
            new TranslationEntry("refund.allCash", "All cash", "Todo efectivo", "Tutto contanti", "全额现金"),
            new TranslationEntry("refund.allCard", "All card", "Todo tarjeta", "Tutto carta", "全额银行卡"),
            new TranslationEntry("refund.splitHalf", "Split 50/50", "Dividir 50/50", "Dividi 50/50", "50/50 拆分"),
            new TranslationEntry("refund.splitTooltip", "Half cash, half card", "Mitad efectivo, mitad tarjeta", "Meta contanti, meta carta", "一半现金，一半银行卡"),
            new TranslationEntry("refund.zero", "Zero", "Cero", "Azzera", "清零"),

            new TranslationEntry("settings.shopTitle", "Official shop data", "Datos oficiales del local", "Dati negozio ufficiali", "官方店铺数据"),
            new TranslationEntry("printer.searchingQueues", "Looking for printers…", "Buscando impresoras…", "Ricerca stampanti…", "正在查找打印机…"),
            new TranslationEntry("printer.emptyQueues", "No printers found", "No se encontraron impresoras", "Nessuna stampante trovata", "未找到打印机"),
            new TranslationEntry("printer.staleQueues", "List out of date · reload", "Lista desactualizada · recarga", "Elenco non aggiornato · ricarica", "列表已过期 · 请刷新"),
            new TranslationEntry("printer.previewFailed", "Preview unavailable · reload", "Vista previa no disponible · recarga", "Anteprima non disponibile · ricarica", "无法预览 · 请刷新"),
            new TranslationEntry("settings.saving", "Saving…", "Guardando…", "Salvataggio…", "正在保存…"),
            new TranslationEntry("settings.saved", "Saved", "Guardado", "Salvato", "已保存"),
            new TranslationEntry("settings.saveFailed", "Not saved · select again to retry", "Sin guardar · vuelve a elegir", "Non salvato · scegli di nuovo", "未保存 · 请重新选择"),
            new TranslationEntry("settings.configuredPrinter", "Configured · {0}", "Configurada · {0}", "Configurata · {0}", "已配置 · {0}"),
            new TranslationEntry("settings.defaultPrinter", "Windows default", "Predeterminada de Windows", "Predefinita Windows", "Windows 默认"),
            new TranslationEntry("settings.noPrinter", "No printer selected", "Sin impresora seleccionada", "Nessuna stampante scelta", "未选择打印机"),
            new TranslationEntry("settings.currentLanguage", "English", "Español", "Italiano", "简体中文"),
            new TranslationEntry("settings.hubIntro", "Choose what you want to configure.", "Elige que quieres configurar.", "Scegli cosa configurare.", "选择要配置的内容。"),
            new TranslationEntry("settings.groupStore", "Store and checkout", "Local y caja", "Negozio e cassa", "店铺与收银"),
            new TranslationEntry("settings.groupWorkstation", "Workstation", "Puesto de caja", "Postazione", "收银工作站"),
            new TranslationEntry("settings.groupAdministration", "Administration and support", "Administracion y soporte", "Amministrazione e supporto", "管理与支持"),
            new TranslationEntry("settings.cardShopHelp", "Read-only fiscal and shop identity.", "Identidad fiscal y del local solo lectura.", "Identita fiscale e negozio in sola lettura.", "只读税务和店铺身份。"),
            new TranslationEntry("settings.cardOnlineAccessHelp", "Retry the configured Admin Web access and catalog download.", "Reintenta el acceso configurado a Admin Web y la descarga del catalogo.", "Riprova l'accesso Admin Web configurato e il download del catalogo.", "重试已配置的 Admin Web 访问和目录下载。"),
            new TranslationEntry("notice.info", "Info", "Informacion", "Info", "信息"),
            new TranslationEntry("notice.success", "Success", "Correcto", "Successo", "成功"),
            new TranslationEntry("notice.warning", "Warning", "Advertencia", "Attenzione", "警告"),
            new TranslationEntry("notice.error", "Error", "Error", "Errore", "错误"),
            new TranslationEntry("notice.dismiss", "Dismiss notification", "Cerrar notificacion", "Chiudi notifica", "关闭通知"),
            new TranslationEntry("settings.cardPrinterHelp", "Printer, test print and cash drawer.", "Impresora, prueba de impresion y caja.", "Stampante, stampa test e cassetto.", "打印机、测试打印和钱箱。"),
            new TranslationEntry("settings.cardDatabaseHelp", "Backup, export, restore and diagnostics.", "Backup, exportacion, restore y diagnostico.", "Backup, export, ripristino e diagnostica.", "备份、导出、恢复和诊断。"),
            new TranslationEntry("settings.cardUsersHelp", "Users, roles and permissions.", "Usuarios, roles y permisos.", "Utenti, ruoli e permessi.", "用户、角色和权限。"),
            new TranslationEntry("settings.cardLanguageHelp", "Choose the app language.", "Elige el idioma de la app.", "Scegli la lingua dell'app.", "选择应用语言。"),
            new TranslationEntry("settings.cartView.title", "Cart view", "Vista del carrito", "Vista carrello", "购物车视图"),
            new TranslationEntry("settings.cartView.cardHelp", "Choose between compact rows and a grid with images.", "Elige entre filas compactas y una cuadrícula con imágenes.", "Scegli tra modalità compatta a righe e griglia con immagini.", "选择紧凑列表或图片网格模式。"),
            new TranslationEntry("settings.cartView.dialogHelp", "Choose how products are shown in the POS cart.", "Elige cómo se muestran los productos en el carrito del POS.", "Scegli come visualizzare i prodotti nel carrello POS.", "选择 POS 购物车中商品的显示方式。"),
            new TranslationEntry("settings.cartView.rows", "Rows", "Filas", "Righe", "列表"),
            new TranslationEntry("settings.cartView.grid", "Grid with images", "Cuadrícula con imágenes", "Griglia con immagini", "图片网格"),
            new TranslationEntry("settings.cartView.rowsDescription", "Compact view without images; uses fewer resources.", "Vista compacta sin imágenes; utiliza menos recursos.", "Vista compatta senza immagini, usa meno risorse.", "紧凑列表模式，不显示图片，占用资源更少。"),
            new TranslationEntry("settings.cartView.gridDescription", "Shows products as cards with thumbnails.", "Muestra los productos como tarjetas con miniaturas.", "Mostra i prodotti come schede con miniatura.", "以带商品缩略图的卡片方式显示商品。"),
            new TranslationEntry("settings.cartView.recommended", "Recommended for lower-powered PCs.", "Recomendada para equipos menos potentes.", "Consigliata per PC meno potenti.", "推荐性能较低的电脑使用。"),
            new TranslationEntry("settings.cartView.lowPowerNote", "Rows remain recommended on Windows 7 computers with limited resources.", "Las filas siguen siendo recomendadas en equipos con Windows 7 y recursos limitados.", "La modalità a righe resta consigliata sui computer Windows 7 con risorse limitate.", "在资源有限的 Windows 7 电脑上，仍建议使用列表模式。"),
            new TranslationEntry("settings.cartView.saveError", "The cart view preference could not be saved.", "No se pudo guardar la preferencia de vista del carrito.", "Impossibile salvare la preferenza della vista carrello.", "无法保存购物车视图设置。"),
            new TranslationEntry("settings.cardAboutHelp", "App information, paths and logs.", "Informacion de app, rutas y logs.", "Info app, percorsi e log.", "应用信息、路径和日志。"),
            new TranslationEntry("settings.cardSyncCenterHelp", "Incremental catalog, queues and safe repair diagnostics.", "Catalogo incremental, colas y diagnostico de reparacion segura.", "Catalogo incrementale, code e diagnostica di riparazione sicura.", "增量目录、队列与安全修复诊断。"),
            new TranslationEntry("settings.officialSourceAdminWeb", "Admin Web / Master Console", "Admin Web / Consola Maestra", "Admin Web / Master Console", "Admin Web / 主控台"),
            new TranslationEntry("settings.readOnlyBadge", "Read-only", "Solo lectura", "Sola lettura", "只读"),
            new TranslationEntry("settings.syncOverview", "Offline and sync status", "Estado offline y sincronizacion", "Stato offline e sincronizzazione", "离线与同步状态"),
            new TranslationEntry("settings.syncDetails", "Technical sync details", "Detalles tecnicos de sincronizacion", "Dettagli tecnici di sincronizzazione", "同步技术详情"),
            new TranslationEntry("settings.shopReadOnly", "Read-only. Profile and fiscal identity changes are made in Master Console; Win7POS uses this cache offline too.", "Solo lectura. Los cambios de perfil e identidad fiscal se hacen en Master Console; Win7POS usa esta cache tambien offline.", "Sola lettura. Le modifiche a profilo e identita fiscale si fanno in Master Console; Win7POS usa questa cache anche offline.", "只读。资料和税务身份在 Master Console 修改；Win7POS 离线时也使用此缓存。"),
            new TranslationEntry("settings.shopName", "Shop name:", "Nombre local:", "Nome negozio:", "店铺名称："),
            new TranslationEntry("settings.shopCode", "Shop code:", "Codigo shop:", "Codice shop:", "店铺代码："),
            new TranslationEntry("settings.address", "Address:", "Direccion:", "Indirizzo:", "地址："),
            new TranslationEntry("settings.city", "City:", "Ciudad:", "Citta:", "城市："),
            new TranslationEntry("settings.companyRut", "Company RUT:", "RUT empresa:", "RUT azienda:", "公司 RUT："),
            new TranslationEntry("settings.businessGiro", "Business giro:", "Giro:", "Giro:", "经营范围："),
            new TranslationEntry("settings.phone", "Phone:", "Telefono:", "Telefono:", "电话："),
            new TranslationEntry("settings.receiptFooter", "Receipt footer:", "Footer recibo:", "Footer ricevuta:", "小票页脚："),
            new TranslationEntry("settings.lastBoleta", "Last reserved boleta:", "Ultima boleta reservada:", "Ultima boleta prenotata:", "最后预留的 boleta："),
            new TranslationEntry("settings.catalogRepairAction", "Repair catalog", "Reparar catalogo", "Ripara catalogo", "修复目录"),
            new TranslationEntry("settings.catalogRepairTitle", "Catalog repair", "Reparacion del catalogo", "Riparazione catalogo", "目录修复"),
            new TranslationEntry("settings.catalogRepairConfirm", "Download a complete authoritative catalog and replace the local catalog state? Sales stay blocked until reconciliation and safety checks complete.", "Descargar un catalogo oficial completo y reemplazar el estado local? Las ventas quedan bloqueadas hasta completar la reconciliacion y los controles de seguridad.", "Scaricare il catalogo autorevole completo e sostituire lo stato locale? Le vendite restano bloccate fino al completamento della riconciliazione e dei controlli di sicurezza.", "下载完整权威目录并替换本地目录状态？完成对账和安全检查前将禁止销售。"),
            new TranslationEntry("settings.catalogRepairInProgress", "Catalog repair in progress...", "Reparacion del catalogo en curso...", "Riparazione catalogo in corso...", "正在修复目录……"),
            new TranslationEntry("settings.catalogRepairCompleted", "Catalog repair completed after {0} page(s); {1} product row(s) applied. Review the verification state above.", "Reparacion completada despues de {0} pagina(s); {1} producto(s) aplicados. Revisar el estado de verificacion anterior.", "Riparazione completata dopo {0} pagina/e; {1} prodotti applicati. Verificare lo stato di controllo riportato sopra.", "目录修复已在 {0} 页后完成；已应用 {1} 条商品记录。请查看上方验证状态。"),
            new TranslationEntry("settings.catalogRepairFailed", "Catalog repair did not complete ({0}). Review connectivity and catalog diagnostics.", "La reparacion del catalogo no se completo ({0}). Revisar conectividad y diagnostico del catalogo.", "La riparazione catalogo non e stata completata ({0}). Verificare connettivita e diagnostica catalogo.", "目录修复未完成（{0}）。请检查连接和目录诊断。")
        };

        private sealed class TranslationEntry
        {
            public TranslationEntry(string key, string en, string es, string it, string zhCn)
            {
                Key = key;
                En = en;
                Es = es;
                It = it;
                ZhCn = zhCn;
            }

            public string Key { get; private set; }
            public string En { get; private set; }
            public string Es { get; private set; }
            public string It { get; private set; }
            public string ZhCn { get; private set; }
        }
    }

    public sealed class SupportedLanguageOption
    {
        public SupportedLanguageOption(string code, string displayName)
        {
            Code = code;
            DisplayName = displayName;
        }

        public string Code { get; private set; }
        public string DisplayName { get; private set; }

        public override string ToString()
        {
            return DisplayName ?? Code ?? string.Empty;
        }
    }
}

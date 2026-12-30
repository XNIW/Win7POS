using System;
using System.Collections.Generic;
using System.Globalization;
using System.Drawing;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Win7POS.Core;
using Win7POS.Core.Receipt;
using Win7POS.Wpf.Infrastructure;
using Win7POS.Wpf.Localization;

namespace Win7POS.Wpf.Printing
{
    // After entering Print the driver may already have accepted some pages.
    internal sealed class PrintSubmissionException : InvalidOperationException
    {
        internal PrintSubmissionException(Exception cause)
            : base(PosLocalization.T("printer.uncertain"), cause) { }
    }

    public sealed class WindowsSpoolerReceiptPrinter : IReceiptPrinter
    {
        private static readonly FileLogger _logger = new FileLogger("WindowsSpoolerReceiptPrinter");
        private static readonly object PrinterEffectSync = new object();
        private static readonly Dictionary<string, Task> PrinterEffectTails =
            new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);
        private const string SiiMarker = "Timbre Electrónico SII";

        // regolazioni richieste: spazio bianco sopra QR + QR più stretto su carta
        private const float QrWidthMm = 50f;
        private const float QrTopGapMm = 6f;
        private const float QrBottomGapMm = 3f;
        private const float SaleCodeBarcodeGapMm = 4f;

        private static bool IsSiiMarker(string line)
            => string.Equals((line ?? "").Trim(), SiiMarker, StringComparison.OrdinalIgnoreCase);

        private const string Code128Placeholder = "[Codice a barre Code128 stampato sotto]";
        private static bool IsCode128Placeholder(string line)
            => string.Equals((line ?? "").Trim(), Code128Placeholder, StringComparison.OrdinalIgnoreCase);

        private static string NormalizeSaleCodeForBarcode(string saleCode)
        {
            var normalized = (saleCode ?? string.Empty).Trim();
            return normalized.Length == 0 ? null : normalized;
        }

        private static float MmToHundredthsInch(float mm) => (mm / 25.4f) * 100f;

        public async Task PrintAsync(string receiptText, ReceiptPrintOptions opt)
        {
            if (receiptText == null) throw new ArgumentNullException(nameof(receiptText));
            if (opt == null) throw new ArgumentNullException(nameof(opt));
            ReceiptDocumentPolicy.EnsureValidDocument(receiptText);
            PrinterHardwareSafety.DemandHardwareOutputAllowed();
            if (!ReceiptPrintOptions.IsValidCopyCount(opt.Copies))
                throw new InvalidOperationException(PosLocalization.T("printer.invalidCopies"));

            // Sales history in SQLite is the only receipt archive. Printing never
            // creates an automatic image/PDF/text copy on disk.
            var snapshot = CloneOptions(opt);
            var printTask = StartExclusivePrinterEffect(
                snapshot.PrinterName,
                () => PrintOnce(receiptText, snapshot));
            await AwaitEffectWithinTimeoutAsync(
                printTask,
                PosLocalization.T("printer.printTimedOut")).ConfigureAwait(false);
        }

        private const byte EscPosEscape = 27;
        private const byte EscPosPulse = 112;

        public async Task OpenCashDrawerAsync(ReceiptPrintOptions opt)
        {
            PrinterHardwareSafety.DemandHardwareOutputAllowed();
            if (opt == null) return;
            var printerName = (opt.PrinterName ?? string.Empty).Trim();
            var bytes = ParseCashDrawerCommand(opt.CashDrawerCommand);
            var drawerTask = StartExclusivePrinterEffect(
                printerName,
                () => TryOpenCashDrawer(printerName, bytes));
            await AwaitEffectWithinTimeoutAsync(
                drawerTask,
                PosLocalization.T("printer.drawerTimedOut")).ConfigureAwait(false);
        }

        public static bool IsCashDrawerCommandValid(string command)
        {
            try
            {
                ParseCashDrawerCommand(command);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        /// <summary>ESC/POS kick drawer: ESC p m t1 t2. Non usa fallback sulla stampante predefinita Windows.</summary>
        private static void TryOpenCashDrawer(string printerName, byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return;

            var effectivePrinter = (printerName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(effectivePrinter))
                throw new InvalidOperationException(PosLocalization.T("printer.cashDrawerNotConfigured"));

            var bytesStr = string.Join(",", bytes.Select(b => b.ToString()));
            _logger.LogInfo("CashDrawer: stampante=\"" + effectivePrinter + "\" bytes=[" + bytesStr + "]");
            try
            {
                RawPrinterHelper.SendBytesToPrinter(effectivePrinter, bytes);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CashDrawer SendBytes failed");
                throw;
            }
        }

        public const int MaximumCashDrawerCommandLength = 64;

        private static byte[] ParseCashDrawerCommand(string cmd)
        {
            if (cmd == null ||
                cmd.Length > MaximumCashDrawerCommandLength ||
                string.IsNullOrWhiteSpace(cmd))
                throw InvalidCashDrawerCommand();

            cmd = cmd.Trim();

            // Accetta la sintassi storica con virgole, punti e virgola o spazi, ma
            // non ignora mai token vuoti o caratteri non numerici. Un comando non
            // vuoto malformato deve fallire prima di raggiungere lo spooler.
            if (cmd.Any(ch => !(ch >= '0' && ch <= '9') && ch != ',' && ch != ';' && ch != ' ' && ch != '\t'))
                throw InvalidCashDrawerCommand();

            var list = new List<byte>();
            var groups = cmd.Split(new[] { ',', ';' }, StringSplitOptions.None);
            foreach (var group in groups)
            {
                if (string.IsNullOrWhiteSpace(group))
                    throw InvalidCashDrawerCommand();

                var parts = group.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in parts)
                {
                    if (!byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var b))
                        throw InvalidCashDrawerCommand();
                    list.Add(b);
                }
            }

            if (list.Count != 5 ||
                list[0] != EscPosEscape ||
                list[1] != EscPosPulse ||
                (list[2] != 0 && list[2] != 1 && list[2] != 48 && list[2] != 49) ||
                list[3] >= list[4])
            {
                throw InvalidCashDrawerCommand();
            }

            return list.ToArray();
        }

        private static FormatException InvalidCashDrawerCommand()
        {
            return new FormatException(
                "Invalid ESC/POS cash-drawer command. Expected 27,112,m,t1,t2 with m 0/1/48/49, byte timings 0..255 and t1 < t2.");
        }

        private const int PrintAttemptTimeoutMilliseconds = 5000;
        private const int MaximumReceiptPages = 128;
        private const int DefaultCharactersPerLine = 42;
        private const int MinimumCharactersPerLine = 16;
        private const int MaximumCharactersPerLine = 96;
        private const float MinimumReceiptFontSizePoints = 5f;
        private const float PrintableWidthSafetyFactor = 0.97f;

        private static ReceiptPrintOptions CloneOptions(ReceiptPrintOptions source)
        {
            return new ReceiptPrintOptions
            {
                PrinterName = source.PrinterName ?? string.Empty,
                Copies = source.Copies,
                CharactersPerLine = source.CharactersPerLine,
                UseReceiptHeaderStyle = source.UseReceiptHeaderStyle,
                SaleCodeForBarcode = source.SaleCodeForBarcode ?? string.Empty,
                CashDrawerCommand = source.CashDrawerCommand ?? string.Empty
            };
        }

        private static Task StartExclusivePrinterEffect(string printerName, Action effect)
        {
            if (effect == null) throw new ArgumentNullException(nameof(effect));
            var key = (printerName ?? string.Empty).Trim();
            if (key.Length == 0)
                throw new InvalidOperationException(PosLocalization.T("printer.receiptPrinterNotConfigured"));

            Task current;
            lock (PrinterEffectSync)
            {
                if (PrinterEffectTails.TryGetValue(key, out var existing))
                {
                    if (!existing.IsCompleted)
                        throw new InvalidOperationException(
                            PosLocalization.T("printer.effectStillInProgress"));

                    PrinterEffectTails.Remove(key);
                }

                current = Task.Run(effect);
                PrinterEffectTails[key] = current;
            }

            current.ContinueWith(
                completedEffect =>
                {
                    if (completedEffect.IsFaulted)
                    {
                        var ignored = completedEffect.Exception;
                    }

                    lock (PrinterEffectSync)
                    {
                        if (PrinterEffectTails.TryGetValue(key, out var tail) &&
                            ReferenceEquals(tail, completedEffect))
                        {
                            PrinterEffectTails.Remove(key);
                        }
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return current;
        }

        private static async Task AwaitEffectWithinTimeoutAsync(
            Task effectTask,
            string timeoutMessage,
            int timeoutMilliseconds = PrintAttemptTimeoutMilliseconds)
        {
            if (timeoutMilliseconds <= 0)
                throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
            var completed = await Task.WhenAny(
                effectTask,
                Task.Delay(timeoutMilliseconds)).ConfigureAwait(false);
            if (completed != effectTask)
            {
                // The physical operation may still complete after the caller stops
                // waiting. Its exclusive tail rejects every later effect on the
                // same printer until the outcome is no longer indeterminate.
                throw new TimeoutException(timeoutMessage);
            }

            await effectTask.ConfigureAwait(false);
        }

        private static void PrintOnce(string receiptText, ReceiptPrintOptions opt)
        {
            ReceiptDocumentPolicy.EnsureValidDocument(receiptText);
            if (string.IsNullOrWhiteSpace(opt.PrinterName))
                throw new InvalidOperationException(PosLocalization.T("printer.receiptPrinterNotConfigured"));
            if (!ReceiptPrintOptions.IsValidCopyCount(opt.Copies))
                throw new InvalidOperationException(PosLocalization.T("printer.invalidCopies"));

            var lines = receiptText.Replace("\r\n", "\n").Split('\n');
            var lineIndex = 0;
            var saleCodeForBarcode = NormalizeSaleCodeForBarcode(opt.SaleCodeForBarcode);
            var barcodePrinted = string.IsNullOrEmpty(saleCodeForBarcode);
            var pageCount = 0;

            using (var doc = new PrintDocument())
            {
                doc.PrinterSettings.PrinterName = opt.PrinterName;

                if (!doc.PrinterSettings.IsValid)
                    throw new InvalidOperationException(
                        PosLocalization.T("printer.selectedQueueUnavailable"));
                var driverMaximumCopies = doc.PrinterSettings.MaximumCopies;
                if (driverMaximumCopies > 0 && opt.Copies > driverMaximumCopies)
                    throw new InvalidOperationException(
                        PosLocalization.T("printer.copiesUnsupportedByDriver"));
                doc.PrinterSettings.Copies = checked((short)opt.Copies);

                // Margini a zero; offset reale da HardMargin (area non stampabile driver)
                doc.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);

                // Match the selected receipt profile by measured width; keep the driver default if no form matches.
                try
                {
                    var papers = doc.PrinterSettings.PaperSizes.Cast<PaperSize>().ToArray();
                    var profile = Win7POS.Core.Hardware.ReceiptProfilePolicy.FromLegacy(opt.CharactersPerLine != 32);
                    var paperIndex = Win7POS.Core.Hardware.ReceiptProfilePolicy.SelectPaperIndex(profile, papers.Select(paper => paper.Width).ToArray());
                    if (paperIndex >= 0) doc.DefaultPageSettings.PaperSize = papers[paperIndex];
                }
                catch { /* fallback default paper */ }

                Font font = null;
                Font headerFont = null;
                Image siiImg = null;
                StringFormat bodyFormat = null;
                try
                {
                    var siiPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "sii_qrcode.png");
                    if (File.Exists(siiPath))
                    {
                        try { siiImg = Image.FromFile(siiPath); }
                        catch { siiImg = null; }
                    }
                }
                catch { siiImg = null; }

                try
                {
                    // Courier New prima (coerente col preview fiscale), poi fallback Consolas
                    try { font = new Font("Courier New", 9f); }
                    catch { font = new Font("Consolas", 9f); }
                    try { headerFont = new Font(font.FontFamily, 10f, FontStyle.Bold); }
                    catch { headerFont = new Font(font.FontFamily, 9f, FontStyle.Bold); }
                    bodyFormat = new StringFormat(StringFormat.GenericTypographic)
                    {
                        FormatFlags = StringFormatFlags.MeasureTrailingSpaces |
                                      StringFormatFlags.NoWrap
                    };

                    bool headerDone = false;
                    bool useReceiptHeader = opt.UseReceiptHeaderStyle;
                    bool bodyFontFitted = false;

                    doc.PrintPage += (s, e) =>
                    {
                        pageCount++;
                        if (pageCount > MaximumReceiptPages)
                            throw new InvalidOperationException("Receipt exceeded the safe page limit.");
                        var startLineIndex = lineIndex;
                        var startBarcodePrinted = barcodePrinted;

                        // The printer Graphics origin is already translated to the
                        // printable surface. Adding HardMarginX/Y again clips Epson
                        // output twice, so all layout uses the visible graphics bounds.
                        var visibleBounds = e.Graphics.VisibleClipBounds;
                        float x = visibleBounds.Left;
                        float y = visibleBounds.Top;
                        float printableW = visibleBounds.Width;
                        float bottom = visibleBounds.Bottom;

                        // ReceiptFormatter produces fixed-column rows. Fit that declared
                        // column count to the driver's real printable area (not merely the
                        // nominal 80 mm paper width), otherwise Epson hard margins clip the
                        // right-hand characters instead of wrapping them.
                        if (!bodyFontFitted)
                        {
                            var oldFont = font;
                            font = CreateColumnFittedFont(
                                e.Graphics,
                                oldFont,
                                opt.CharactersPerLine,
                                printableW,
                                bodyFormat);
                            oldFont.Dispose();

                            var oldHeaderFont = headerFont;
                            try
                            {
                                headerFont = new Font(
                                    font.FontFamily,
                                    Math.Max(font.Size + 1f, font.Size * 1.12f),
                                    FontStyle.Bold);
                            }
                            catch
                            {
                                headerFont = new Font(font.FontFamily, font.Size, FontStyle.Bold);
                            }
                            oldHeaderFont.Dispose();
                            bodyFontFitted = true;
                        }

                        float bodyLineHeight = font.GetHeight(e.Graphics);

                        while (lineIndex < lines.Length)
                        {
                            var line = lines[lineIndex] ?? "";

                            // Solo per scontrino: prima riga non vuota = nome negozio (grassetto e più grande, centrata)
                            if (useReceiptHeader && !headerDone && !string.IsNullOrWhiteSpace(line))
                            {
                                var text = line.Trim();
                                using (var fittedHeaderFont = CreateTextFittedFont(
                                    e.Graphics,
                                    headerFont,
                                    text,
                                    printableW,
                                    bodyFormat))
                                {
                                    var headerLineHeight = fittedHeaderFont.GetHeight(e.Graphics);
                                    var size = e.Graphics.MeasureString(
                                        text,
                                        fittedHeaderFont,
                                        PointF.Empty,
                                        bodyFormat);
                                    float hx = x + (printableW - size.Width) / 2f;
                                    if (hx < x) hx = x;
                                    if (y + headerLineHeight > bottom)
                                        break;
                                    e.Graphics.DrawString(text, fittedHeaderFont, Brushes.Black, hx, y, bodyFormat);
                                    e.Graphics.DrawString(text, fittedHeaderFont, Brushes.Black, hx + 0.6f, y, bodyFormat); // simulated bold
                                    y += headerLineHeight;
                                }
                                headerDone = true;
                                lineIndex++;
                                continue;
                            }

                            // Se riga marker -> stampa PRIMA il QR, POI la riga "Timbre..." (come nel PDF)
                            if (IsSiiMarker(line) && siiImg != null)
                            {
                                float w = MmToHundredthsInch(QrWidthMm);
                                if (w > printableW) w = printableW;

                                float h = w * siiImg.Height / (float)siiImg.Width;
                                float gapTop = MmToHundredthsInch(QrTopGapMm);
                                float gapBottom = MmToHundredthsInch(QrBottomGapMm);

                                // serve spazio per: gap + img + gap + 1 riga testo
                                if (y + gapTop + h + gapBottom + bodyLineHeight > bottom)
                                    break;

                                // gap sopra
                                y += gapTop;

                                // QR centrato
                                float imgX = x + (printableW - w) / 2f;
                                e.Graphics.DrawImage(siiImg, imgX, y, w, h);
                                y += h + gapBottom;

                                // ORA stampa "Timbre..."
                                e.Graphics.DrawString(line, font, Brushes.Black, x, y, bodyFormat);
                                y += bodyLineHeight;

                                lineIndex++;
                                continue;
                            }

                            if (y + bodyLineHeight > bottom)
                                break;

                            // Non stampare la riga placeholder (rimossa dalla generazione; ignora se presente in testi vecchi)
                            if (IsCode128Placeholder(line))
                            {
                                lineIndex++;
                                continue;
                            }

                            e.Graphics.DrawString(line, font, Brushes.Black, x, y, bodyFormat);
                            y += bodyLineHeight;
                            lineIndex++;
                        }

                        if (lineIndex >= lines.Length && !barcodePrinted)
                        {
                            using (var barcodeBmp = Code128Renderer.Render(saleCodeForBarcode))
                            {
                                if (barcodeBmp != null)
                                {
                                    float barW = printableW;
                                    float gap = MmToHundredthsInch(SaleCodeBarcodeGapMm);
                                    float barH = barW * barcodeBmp.Height / (float)barcodeBmp.Width;

                                    if (y + gap + barH > bottom)
                                    {
                                        // Defer to the next page. The common epilogue
                                        // below verifies that this page made progress.
                                    }
                                    else
                                    {
                                        y += gap;
                                        float barX = x + (printableW - barW) / 2f;
                                        e.Graphics.DrawImage(barcodeBmp, barX, y, barW, barH);
                                        barcodePrinted = true;
                                    }
                                }
                                else
                                {
                                    barcodePrinted = true;
                                }
                            }
                        }

                        e.HasMorePages = lineIndex < lines.Length || !barcodePrinted;
                        EnsurePageProgress(
                            pageCount,
                            e.HasMorePages,
                            startLineIndex,
                            lineIndex,
                            startBarcodePrinted,
                            barcodePrinted);
                    };

                    var cancelled = false;
                    doc.EndPrint += (s, e) =>
                    {
                        cancelled = e.Cancel;
                        if (font != null) font.Dispose();
                        font = null;
                        if (headerFont != null) headerFont.Dispose();
                        headerFont = null;

                        if (siiImg != null) siiImg.Dispose();
                        siiImg = null;
                        if (bodyFormat != null) bodyFormat.Dispose();
                        bodyFormat = null;
                    };

                    doc.PrintController = new StandardPrintController();
                    try
                    {
                        doc.Print();
                    }
                    catch (Exception ex)
                    {
                        throw new PrintSubmissionException(ex);
                    }
                    if (cancelled) throw new PrintSubmissionException(new OperationCanceledException());
                }
                finally
                {
                    if (font != null) font.Dispose();
                    if (headerFont != null) headerFont.Dispose();
                    if (siiImg != null) siiImg.Dispose();
                    if (bodyFormat != null) bodyFormat.Dispose();
                }
            }
        }

        private static void EnsurePageProgress(
            int pageCount,
            bool hasMorePages,
            int startLineIndex,
            int endLineIndex,
            bool startBarcodePrinted,
            bool endBarcodePrinted)
        {
            if (pageCount > MaximumReceiptPages)
                throw new InvalidOperationException("Receipt exceeded the safe page limit.");
            if (hasMorePages &&
                startLineIndex == endLineIndex &&
                startBarcodePrinted == endBarcodePrinted)
            {
                throw new InvalidOperationException(
                    "Receipt page made no progress; printing was stopped safely.");
            }
        }

        private static Font CreateColumnFittedFont(
            Graphics graphics,
            Font sourceFont,
            int charactersPerLine,
            float printableWidth,
            StringFormat format)
        {
            if (graphics == null) throw new ArgumentNullException(nameof(graphics));
            if (sourceFont == null) throw new ArgumentNullException(nameof(sourceFont));
            if (format == null) throw new ArgumentNullException(nameof(format));

            var requestedColumns = charactersPerLine <= 0
                ? DefaultCharactersPerLine
                : charactersPerLine;
            var columns = Math.Max(
                MinimumCharactersPerLine,
                Math.Min(MaximumCharactersPerLine, requestedColumns));
            return CreateSampleFittedFont(
                graphics,
                sourceFont,
                new string('W', columns),
                printableWidth,
                format);
        }

        private static Font CreateTextFittedFont(
            Graphics graphics,
            Font sourceFont,
            string text,
            float printableWidth,
            StringFormat format)
        {
            return CreateSampleFittedFont(
                graphics,
                sourceFont,
                string.IsNullOrEmpty(text) ? "W" : text,
                printableWidth,
                format);
        }

        private static Font CreateSampleFittedFont(
            Graphics graphics,
            Font sourceFont,
            string sample,
            float printableWidth,
            StringFormat format)
        {
            if (graphics == null) throw new ArgumentNullException(nameof(graphics));
            if (sourceFont == null) throw new ArgumentNullException(nameof(sourceFont));
            if (format == null) throw new ArgumentNullException(nameof(format));

            var measuredWidth = graphics.MeasureString(sample, sourceFont, PointF.Empty, format).Width;
            var targetWidth = Math.Max(1f, printableWidth * PrintableWidthSafetyFactor);
            var fittedSize = sourceFont.Size;
            if (measuredWidth > targetWidth && measuredWidth > 0f)
            {
                fittedSize = Math.Max(
                    MinimumReceiptFontSizePoints,
                    sourceFont.Size * targetWidth / measuredWidth);
            }

            return new Font(sourceFont.FontFamily, fittedSize, sourceFont.Style, sourceFont.Unit);
        }
    }
}

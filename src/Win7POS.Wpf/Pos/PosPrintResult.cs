using System;
using Win7POS.Wpf.Localization;
using Win7POS.Wpf.Printing;

namespace Win7POS.Wpf.Pos
{
    internal enum PrintOutcome { NotRequested, NotSent, Queued, Uncertain }

    public sealed class PosPrintResult
    {
        private PosPrintResult(PrintOutcome outcome, string message)
        {
            Outcome = outcome;
            Message = message;
        }

        internal PrintOutcome Outcome { get; }
        public string Message { get; }
        public bool IsQueued => Outcome == PrintOutcome.Queued;
        internal bool NeedsAttention => Outcome == PrintOutcome.NotSent || Outcome == PrintOutcome.Uncertain;

        internal static PosPrintResult NotRequested =>
            new PosPrintResult(PrintOutcome.NotRequested, PosLocalization.T("printer.notRequested"));

        internal static PosPrintResult Queued(string queue)
        {
            if (string.IsNullOrWhiteSpace(queue))
                throw new InvalidOperationException(PosLocalization.T("printer.receiptPrinterNotConfigured"));
            return new PosPrintResult(PrintOutcome.Queued, PosLocalization.F("printer.queued", queue));
        }

        internal static PosPrintResult Failure(Exception error)
        {
            if (error is TimeoutException || error is PrintSubmissionException)
                return new PosPrintResult(PrintOutcome.Uncertain, PosLocalization.T("printer.uncertain"));
            return new PosPrintResult(PrintOutcome.NotSent, PosLocalization.F("printer.notSent", error.Message));
        }

        internal void RequireQueued()
        {
            if (!IsQueued) throw new InvalidOperationException(Message);
        }
    }
}

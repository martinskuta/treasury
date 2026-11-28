namespace Treasury.Api.Integrations;

/// What a PostFinance Kontoauszug says, whichever layout it was read from (ADR-0012): <see
/// cref="PostFinanceKontoauszugPdf"/> reads the current one, <see cref="PostFinanceKontoauszugUntil2026Pdf"/> the
/// one used until January 2026. Nothing is checked against anything else here (that is <see
/// cref="PostFinanceIntegration"/>'s job).
/// <param name="PeriodStart">First day of the period in the document's title.</param>
/// <param name="PeriodEnd">Last day of the period.</param>
/// <param name="Iban">The account's IBAN, without spaces.</param>
/// <param name="Currency">The account's ISO currency code, printed on the first page.</param>
/// <param name="Opening">The "Kontostand" line above the first row.</param>
/// <param name="Closing">The "Kontostand" line below the Total line.</param>
/// <param name="Total">The "Total" line; a statement without rows may have none.</param>
/// <param name="Rows">The table's rows, in document order.</param>
internal sealed record PostFinanceKontoauszug(
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string Iban,
    string Currency,
    PostFinanceKontostand Opening,
    PostFinanceKontostand Closing,
    PostFinanceTotal? Total,
    IReadOnlyList<PostFinanceRow> Rows)
{
    public const string ExportHint =
        "Download the account statement (Kontoauszug) as PDF from PostFinance e-finance, in German, and import " +
        "that file.";
}

/// A "Kontostand" line: the balance at the end of <paramref name="Date"/>.
internal sealed record PostFinanceKontostand(DateOnly Date, decimal Amount);

/// The "Total" line: the sums of the two amount columns, both positive.
internal sealed record PostFinanceTotal(decimal Credit, decimal Debit);

/// <param name="Date">The booking date ("Datum"), carried down from the day's first row.</param>
/// <param name="Text">The lines of the row's text block, as printed.</param>
/// <param name="Credit">"Gutschrift" (money in), positive; a row has either this or <paramref name="Debit"/>.</param>
/// <param name="Debit">"Lastschrift" (money out), positive.</param>
/// <param name="Saldo">The balance after the row, printed on a day's last row only.</param>
/// <param name="Counterparty">Who the money went to or came from, where the layout tells; null otherwise.</param>
/// <param name="IsPrice">The row is a price PostFinance charges.</param>
internal sealed record PostFinanceRow(DateOnly Date, IReadOnlyList<string> Text, decimal? Credit, decimal? Debit,
    decimal? Saldo, string? Counterparty, bool IsPrice);

using System.Globalization;

namespace Treasury.Api.Integrations;

/// "PostFinance" (key postfinance): PostFinance's Kontoauszug PDF, in German (ADR-0012). PostFinance offers no
/// camt.053 for a private account, so this is the only format read.
/// - two layouts, each read by a reader of its own: the current one (<see cref="PostFinanceKontoauszugPdf"/>) and
///   the one used until January 2026 (<see cref="PostFinanceKontoauszugUntil2026Pdf"/>), recognised from the first
///   page's heading; the readers decide what is layout-specific (description, counterparty, prices)
/// - read: the period, the IBAN and currency, the opening and closing Kontostand, the Total line and the rows
/// - a row is dated with its booking date (Datum, printed on a day's first row only); Valuta is ignored
/// - the description is the row's text block, one line per printed line (wrapped words are not rejoined); it is
///   part of what makes a Transaction a duplicate, so it must stay stable
/// - no bank reference: the ids the statement prints exist on some kinds of row only and stay in the description
/// - a price PostFinance charges suggests the Tag "fee"
/// - reading a PDF is fragile, so the file is rejected unless the rows agree with every figure the statement
///   gives: each printed Saldo (one per booking date), the closing Kontostand and the Total line
public sealed class PostFinanceIntegration : IIntegration
{
    public string Key => "postfinance";

    public string Name => "PostFinance";

    /// The Kontoauszug shows the account's IBAN.
    public bool CanProvideIdentifier => true;

    public bool HoldsSeveralCurrencies => false;

    public ParsedStatement Read(SourceFileContent file)
    {
        // A file that isn't in the old layout is the current reader's, which rejects whatever isn't a Kontoauszug.
        var pdf = PostFinanceKontoauszugUntil2026Pdf.Recognises(file.Bytes)
            ? PostFinanceKontoauszugUntil2026Pdf.Read(file.Bytes)
            : PostFinanceKontoauszugPdf.Read(file.Bytes);
        Reconcile(pdf);
        var rows = pdf.Rows.Select(row => new StatementRow(row.Date, Signed(row), pdf.Currency,
            string.Join('\n', row.Text), row.Counterparty)
        {
            SuggestedTags = row.IsPrice ? FeeTags : [],
        }).ToList();
        return new ParsedStatement(rows, [pdf.Iban], new ClosingBalance(pdf.Closing.Date, pdf.Closing.Amount));
    }

    private static decimal Signed(PostFinanceRow row) => row.Credit ?? -row.Debit!.Value;

    /// Rejects the file unless the rows that were read agree with the figures the statement gives.
    private static void Reconcile(PostFinanceKontoauszug pdf)
    {
        string WithCurrency(decimal amount) => $"{Amounts.Format(amount)} {pdf.Currency}";

        var balance = pdf.Opening.Amount;
        foreach (var row in pdf.Rows)
        {
            balance += Signed(row);
            // The Saldo is printed once per booking date, on the day's last row.
            if (row.Saldo is { } saldo && saldo != balance)
                throw Rejected(
                    $"The rows up to \"{row.Text[0]}\" of {Day(row.Date)} give a balance of {WithCurrency(balance)}, " +
                    $"but the statement says {WithCurrency(saldo)}.");
        }

        if (balance != pdf.Closing.Amount)
            throw Rejected(pdf.Rows.Count == 0
                ? $"The statement has no rows, but its opening Kontostand is {WithCurrency(pdf.Opening.Amount)} and its " +
                  $"closing Kontostand is {WithCurrency(pdf.Closing.Amount)}."
                : $"The rows end at a balance of {WithCurrency(balance)}, but the statement's closing Kontostand is " +
                  $"{WithCurrency(pdf.Closing.Amount)}.");

        if (pdf.Total is not { } total) return;
        var credit = pdf.Rows.Sum(r => r.Credit ?? 0);
        if (credit != total.Credit)
            throw Rejected(
                $"The Gutschrift amounts add up to {WithCurrency(credit)}, but the statement's Total line says " +
                $"{WithCurrency(total.Credit)}.");
        var debit = pdf.Rows.Sum(r => r.Debit ?? 0);
        if (debit != total.Debit)
            throw Rejected(
                $"The Lastschrift amounts add up to {WithCurrency(debit)}, but the statement's Total line says " +
                $"{WithCurrency(total.Debit)}.");
    }

    /// The statement and what Treasury read from it disagree: importing could store wrong numbers.
    private static StatementFormatException Rejected(string what) => new(
        $"{what} Treasury may have misread the PDF, or the statement is not one it can import. Nothing was imported.");

    /// The Tag suggested for a price PostFinance charges.
    private static readonly IReadOnlyList<string> FeeTags = ["fee"];

    private static string Day(DateOnly date) => date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
}

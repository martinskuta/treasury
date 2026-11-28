using System.Globalization;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Treasury.Api.Integrations;

/// Reads PostFinance's Kontoauszug PDF (German) in the layout used until January 2026, which PostFinance still serves
/// for those months (ADR-0012). It shares nothing with <see cref="PostFinanceKontoauszugPdf"/>, the current layout's
/// reader, so that it can be removed on its own. How it differs from the current layout:
/// - the first page's title line also has the statement's date ("Kontoauszug 01.11.2016 - 30.11.2016 Datum:
///   01.12.2016"), and the currency is printed on its own, above the IBAN
/// - the PDF splits some words into touching pieces ("E-F" "INANCE"), which are joined; and the text has wide gaps
///   between some words ("3030   BERN"), which become one space
/// - the counterparty is the line after "AUFTRAGGEBER:", "ABSENDER:" or "ZAHLUNGSEMPFÄNGER:", or for an e-finance
///   payment ("E-FINANCE 01-12345-6") the payee's name on the line after it, joined with the next line when it ends
///   in a hyphen; PostFinance for its own prices; empty otherwise
/// - a row whose text starts with "PREIS FÜR" is a price PostFinance charges, as in the current layout (not yet
///   checked against a real statement of this layout)
internal static class PostFinanceKontoauszugUntil2026Pdf
{
    private const string ExportHint = PostFinanceKontoauszug.ExportHint;

    /// Whether the file is a PDF whose first page has this layout's title line. Anything else, including a file that
    /// isn't a PDF, is left to the current layout's reader, which says what is wrong with it.
    public static bool Recognises(byte[] bytes)
    {
        if (bytes.AsSpan(0, Math.Min(bytes.Length, 1024)).IndexOf("%PDF-"u8) < 0) return false;
        try
        {
            using var document = PdfDocument.Open(bytes);
            return document.NumberOfPages > 0 && Lines(document.GetPage(1)).Any(l => Title.IsMatch(l.Text));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// The statement is read from word positions, not from its text: a row's text is a block of several lines
    /// beside its amounts, and the amounts are told apart only by the column they are right-aligned to.
    public static PostFinanceKontoauszug Read(byte[] bytes)
    {
        List<List<Line>> pages;
        try
        {
            using var document = PdfDocument.Open(bytes);
            pages = document.GetPages().Select(Lines).ToList();
        }
        catch (Exception e)
        {
            throw new StatementFormatException($"This PDF couldn't be opened ({e.Message}). {ExportHint}");
        }

        var first = pages.FirstOrDefault() ?? [];
        var header = first.FirstOrDefault(IsTableHeader);
        var heading = header is null ? [] : first.Where(l => l.Y > header.Y).ToList();
        var title = heading.Select(l => Title.Match(l.Text)).FirstOrDefault(m => m.Success);
        var iban = heading.Select(l => IbanLine.Match(l.Text)).FirstOrDefault(m => m.Success);
        var currency = heading.Select(l => CurrencyLine.Match(l.Text)).FirstOrDefault(m => m.Success);
        if (title is null || iban is null || currency is null
            || !TryDate(title.Groups["from"].Value, "dd.MM.yyyy", out var periodStart)
            || !TryDate(title.Groups["to"].Value, "dd.MM.yyyy", out var periodEnd))
            throw new StatementFormatException($"This PDF isn't a PostFinance Kontoauszug in German. {ExportHint}");

        var table = new Table();
        for (var i = 0; i < pages.Count && table.Closing is null; i++) table.ReadPage(pages[i], i + 1);

        return new PostFinanceKontoauszug(periodStart, periodEnd, iban.Groups["iban"].Value.Replace(" ", ""),
            currency.Groups["currency"].Value,
            table.Opening ?? throw Unreadable("the opening Kontostand wasn't found"),
            table.Closing ?? throw Unreadable("the closing Kontostand wasn't found"),
            table.Total ?? (table.Rows.Count == 0 ? null : throw Unreadable("the table has no Total line")),
            table.Rows.Select(r => new PostFinanceRow(r.Date, r.Text, r.Credit, r.Debit, r.Saldo,
                Counterparty(r.Text), IsPrice(r.Text))).ToList());
    }

    /// The statement's layout wasn't what Treasury expects.
    private static StatementFormatException Unreadable(string what) => new(
        $"Treasury couldn't read this PostFinance Kontoauszug (layout until January 2026): {what}. Nothing was " +
        "imported.");

    /// "Kontoauszug 01.11.2016 - 30.11.2016 Datum: 01.12.2016": the period, then the statement's date.
    private static readonly Regex Title = new(
        @"^Kontoauszug (?<from>\d{2}\.\d{2}\.\d{4}) - (?<to>\d{2}\.\d{2}\.\d{4}) Datum: \d{2}\.\d{2}\.\d{4}$");

    /// "IBAN CH93 0076 2011 6238 5295 7".
    private static readonly Regex IbanLine = new(@"^IBAN (?<iban>[A-Z]{2}\d{2}(?: ?[A-Z0-9])+)$");

    /// The currency, printed on its own at the right margin above the IBAN, so close to the account number's line
    /// that it may be read as part of it ("Kontonummer 31-123456-7 CHF").
    private static readonly Regex CurrencyLine = new(@"^(?:Kontonummer \S+ )?(?<currency>[A-Z]{3})$");

    /// "5.00", "10 019.10", "-1 250.00": a space between thousands, a dot before the decimals.
    private static readonly Regex Amount = new(@"^(?<sign>-)?(?<number>\d{1,3}(?: \d{3})*\.\d{2})$");

    private static readonly string[] HeaderNames = ["Datum", "Text", "Gutschrift", "Lastschrift", "Valuta", "Saldo"];

    private static bool IsTableHeader(Line line) => HeaderNames.All(name => line.Words.Any(w => w.Text == name));

    private static bool TryDate(string text, string format, out DateOnly date) =>
        DateOnly.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static decimal ParseAmount(string text, string where)
    {
        var match = Amount.Match(text);
        if (!match.Success) throw Unreadable($"'{text}' ({where}) is not an amount");
        var number = decimal.Parse(match.Groups["number"].Value.Replace(" ", ""), CultureInfo.InvariantCulture);
        return match.Groups["sign"].Success ? -number : number;
    }

    // ---- the row's meaning ----

    private static readonly string[] CounterpartyLabels = ["AUFTRAGGEBER:", "ABSENDER:", "ZAHLUNGSEMPFÄNGER:"];

    private static bool IsPrice(List<string> text) => text[0].StartsWith("PREIS FÜR", StringComparison.Ordinal);

    private static string? Counterparty(List<string> text)
    {
        if (IsPrice(text)) return "PostFinance";
        for (var i = 0; i < text.Count - 1; i++)
            if (CounterpartyLabels.Contains(text[i])) return text[i + 1];
        if (text.Count < 2 || !text[0].StartsWith("E-FINANCE ", StringComparison.Ordinal)) return null;
        // A name wrapped at a hyphen ("SWICA GESUNDHEITS-" over "ORGANISATION") is one name.
        return text[1].EndsWith('-') && text.Count > 2 ? text[1] + text[2] : text[1];
    }

    // ---- words to lines ----

    /// A word as the statement means it: pieces of a word the PDF split ("E-F" "INANCE") are joined.
    private sealed record Word(string Text, double Left, double Right);

    private sealed record Line(double Y, IReadOnlyList<Word> Words)
    {
        public string Text { get; } = string.Join(' ', Words.Select(w => w.Text));
    }

    /// The page's words as lines, top to bottom, each line left to right. The print code that runs up the left
    /// margin is dropped (it is not horizontal).
    private static List<Line> Lines(Page page)
    {
        var lines = new List<List<UglyToad.PdfPig.Content.Word>>();
        foreach (var word in page.GetWords()
                     .Where(w => w.Letters.Count > 0 && w.TextOrientation == TextOrientation.Horizontal)
                     .OrderByDescending(Baseline))
            if (lines.Count > 0 && Baseline(lines[^1][0]) - Baseline(word) < 2) lines[^1].Add(word);
            else lines.Add([word]);
        return lines.Select(l => new Line(Baseline(l[0]), Joined(l.OrderBy(w => w.BoundingBox.Left)))).ToList();
    }

    /// The line's words, with the pieces that touch (less than a point apart) joined into one.
    private static List<Word> Joined(IEnumerable<UglyToad.PdfPig.Content.Word> words)
    {
        var joined = new List<Word>();
        foreach (var word in words)
        {
            var box = word.BoundingBox;
            if (joined.Count > 0 && box.Left - joined[^1].Right < 1)
                joined[^1] = new Word(joined[^1].Text + word.Text, joined[^1].Left, box.Right);
            else joined.Add(new Word(word.Text, box.Left, box.Right));
        }
        return joined;
    }

    private static double Baseline(UglyToad.PdfPig.Content.Word word) => word.Letters[0].StartBaseLine.Y;

    // ---- lines to rows ----

    /// Walks the table's lines page by page. The table may run over several pages, each with its own header; a
    /// row's text block may continue on the next page.
    private sealed class Table
    {
        public PostFinanceKontostand? Opening { get; private set; }
        public PostFinanceKontostand? Closing { get; private set; }
        public PostFinanceTotal? Total { get; private set; }
        public List<RowInProgress> Rows { get; } = [];
        private DateOnly? _date;

        public void ReadPage(List<Line> lines, int page)
        {
            var header = lines.FirstOrDefault(IsTableHeader)
                ?? throw Unreadable($"page {page} has no table header, but the closing Kontostand wasn't reached yet");
            var columns = Columns.Of(header);
            // What is above the header is the page's own heading (title, account number, IBAN, page number).
            foreach (var line in lines.Where(l => l.Y < header.Y))
            {
                if (Closing is not null) return; // whatever follows the closing Kontostand is not the table
                TableLine(columns.Split(line, page), $"page {page}, line '{line.Text}'");
            }
        }

        private void TableLine(Cells cells, string where)
        {
            var hasAmount = cells.Credit.Length > 0 || cells.Debit.Length > 0;
            if (cells.Text == "Kontostand" && !hasAmount && cells.Valuta.Length == 0 && cells.Date.Length > 0
                && cells.Saldo.Length > 0)
            {
                var kontostand = new PostFinanceKontostand(Date(cells.Date, where), ParseAmount(cells.Saldo, where));
                if (Opening is null) Opening = kontostand;
                else Closing = kontostand;
                return;
            }
            if (Opening is null) throw Unreadable($"the table doesn't start with the opening Kontostand ({where})");

            if (cells.Text == "Total" && cells.Date.Length == 0 && cells.Valuta.Length == 0 && cells.Saldo.Length == 0)
            {
                if (Total is not null) throw Unreadable($"the table has two Total lines ({where})");
                Total = new PostFinanceTotal(
                    cells.Credit.Length > 0 ? ParseAmount(cells.Credit, where) : 0,
                    cells.Debit.Length > 0 ? ParseAmount(cells.Debit, where) : 0);
                return;
            }
            if (Total is not null) throw Unreadable($"the table continues after its Total line ({where})");

            if (hasAmount)
            {
                // A row starts on the line that has its amount; the date is printed on a day's first row only.
                if (cells.Credit.Length > 0 && cells.Debit.Length > 0)
                    throw Unreadable($"a row has both a Gutschrift and a Lastschrift ({where})");
                if (cells.Text.Length == 0) throw Unreadable($"a row has an amount but no text ({where})");
                if (cells.Date.Length > 0) _date = Date(cells.Date, where);
                Rows.Add(new RowInProgress(
                    _date ?? throw Unreadable($"the first row has no date ({where})"),
                    cells.Credit.Length > 0 ? ParseAmount(cells.Credit, where) : null,
                    cells.Debit.Length > 0 ? ParseAmount(cells.Debit, where) : null,
                    cells.Saldo.Length > 0 ? ParseAmount(cells.Saldo, where) : null)
                {
                    Text = { cells.Text },
                });
                return;
            }

            // Anything else can only be a further line of the text of the row above.
            if (cells.Text.Length == 0 || cells.Date.Length > 0 || cells.Valuta.Length > 0 || cells.Saldo.Length > 0
                || Rows.Count == 0)
                throw Unreadable($"the table has a line that is neither a row nor part of a row's text ({where})");
            Rows[^1].Text.Add(cells.Text);
        }

        private static DateOnly Date(string text, string where) =>
            TryDate(text, "dd.MM.yy", out var date) ? date : throw Unreadable($"'{text}' is not a date ({where})");
    }

    private sealed record RowInProgress(DateOnly Date, decimal? Credit, decimal? Debit, decimal? Saldo)
    {
        public List<string> Text { get; } = [];
    }

    private sealed record Cells(string Date, string Text, string Credit, string Debit, string Valuta, string Saldo);

    /// Where the table's columns are, taken from its header. Datum and Text are left-aligned; Gutschrift,
    /// Lastschrift, Valuta and Saldo are right-aligned to the right edge of their header word.
    private sealed class Columns(double textLeft, double[] rights)
    {
        public static Columns Of(Line header)
        {
            Word Header(string name) => header.Words.First(w => w.Text == name);
            return new Columns(Header("Text").Left, HeaderNames[2..].Select(name => Header(name).Right).ToArray());
        }

        /// The line's words in runs: words less than a few points apart are one cell ("11 915.56"). A run that
        /// ends at a right-aligned column's edge is that column's; a run left of the Text column is the date;
        /// every other run is text, however wide the gap before it.
        public Cells Split(Line line, int page)
        {
            var date = new List<string>();
            var text = new List<string>();
            var right = rights.Select(_ => new List<string>()).ToArray();
            foreach (var run in Runs(line.Words))
            {
                var runText = string.Join(' ', run.Select(w => w.Text));
                var (left, end) = (run[0].Left, run[^1].Right);
                var column = Array.FindIndex(rights, r => Math.Abs(r - end) <= 3);
                if (column >= 0) right[column].Add(runText);
                else if (end < textLeft - 3) date.Add(runText);
                else if (left >= textLeft - 3 && end < rights[0] - 3) text.Add(runText);
                else throw Unreadable($"page {page}, line '{line.Text}' has something outside the table's columns");
            }
            string Cell(int i) => string.Join(' ', right[i]);
            return new Cells(string.Join(' ', date), string.Join(' ', text), Cell(0), Cell(1), Cell(2), Cell(3));
        }

        private static List<List<Word>> Runs(IReadOnlyList<Word> words)
        {
            var runs = new List<List<Word>>();
            foreach (var word in words)
                if (runs.Count > 0 && word.Left - runs[^1][^1].Right < 5) runs[^1].Add(word);
                else runs.Add([word]);
            return runs;
        }
    }
}

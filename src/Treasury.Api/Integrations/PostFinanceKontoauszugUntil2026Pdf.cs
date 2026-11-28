using System.Globalization;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Treasury.Api.Integrations;

/// Reads PostFinance's Kontoauszug PDF (German) in the layout used until January 2026, which PostFinance still serves
/// for those months (ADR-0012). It shares nothing with <see cref="PostFinanceKontoauszugPdf"/>, the current layout's
/// reader, so that it can be removed on its own. How it differs from the current layout:
/// - the first page's title line also has the statement's date ("Kontoauszug 01.11.2016 - 30.11.2016 Datum:
///   01.12.2016"), and the currency is printed on its own at the right margin, a point above the account number or
///   (from 2018) the IBAN
/// - the PDF splits some words into touching pieces ("E-F" "INANCE"), which are joined; and the text has wide gaps
///   between some words ("3030   BERN"), which become one space
/// - rows are told apart by the gap between them, not by the line with the amount: under a heading the amount is on
///   a row's second line, which may even be on the next page
/// - PostFinance's prices are listed under a dated heading, "31.12.16 Preise": a payment under it is a price, and
///   "Preise" is the first line of its description; a credit under it (the interest) is not. A row whose text
///   starts with "PREIS FÜR", as in the current layout, is a price too
/// - the counterparty is the line after "AUFTRAGGEBER:", "ABSENDER:" or "ZAHLUNGSEMPFÄNGER:", or for an e-finance
///   payment ("E-FINANCE 01-12345-6") the payee's name on the line after it, joined with the next line when it ends
///   in a hyphen; PostFinance for its own prices; empty otherwise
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
        var currency = heading.SelectMany(l => l.Words).FirstOrDefault(IsCurrency);
        if (title is null || iban is null || currency is null
            || !TryDate(title.Groups["from"].Value, "dd.MM.yyyy", out var periodStart)
            || !TryDate(title.Groups["to"].Value, "dd.MM.yyyy", out var periodEnd))
            throw new StatementFormatException($"This PDF isn't a PostFinance Kontoauszug in German. {ExportHint}");

        var table = new Table();
        for (var i = 0; i < pages.Count && table.Closing is null; i++) table.ReadPage(pages[i], i + 1);

        return new PostFinanceKontoauszug(periodStart, periodEnd, iban.Groups["iban"].Value.Replace(" ", ""),
            currency.Text,
            table.Opening ?? throw Unreadable("the opening Kontostand wasn't found"),
            table.Closing ?? throw Unreadable("the closing Kontostand wasn't found"),
            table.Total ?? (table.Rows.Count == 0 ? null : throw Unreadable("the table has no Total line")),
            table.Rows.Select(r =>
            {
                var price = r.IsPrice || r.Text[0].StartsWith("PREIS FÜR", StringComparison.Ordinal);
                return new PostFinanceRow(r.Date, r.Text, r.Credit, r.Debit, r.Saldo,
                    price ? "PostFinance" : Counterparty(r.Text), price);
            }).ToList());
    }

    /// The statement's layout wasn't what Treasury expects.
    private static StatementFormatException Unreadable(string what) => new(
        $"Treasury couldn't read this PostFinance Kontoauszug (layout until January 2026): {what}. Nothing was " +
        "imported.");

    /// "Kontoauszug 01.11.2016 - 30.11.2016 Datum: 01.12.2016": the period, then the statement's date.
    private static readonly Regex Title = new(
        @"^Kontoauszug (?<from>\d{2}\.\d{2}\.\d{4}) - (?<to>\d{2}\.\d{2}\.\d{4}) Datum: \d{2}\.\d{2}\.\d{4}$");

    /// "IBAN CH93 0076 2011 6238 5295 7", or with the currency read into it (see <see cref="IsCurrency"/>).
    private static readonly Regex IbanLine = new(@"^IBAN (?<iban>[A-Z]{2}\d{2}(?: ?[A-Z0-9])+?)(?: [A-Z]{3})?$");

    /// The currency is printed on its own at the right margin of the heading, so close to the line of the account
    /// number or of the IBAN (whichever comes first, it varies) that it may be read as part of that line.
    private static bool IsCurrency(Word word) => word.Left > 500 && Regex.IsMatch(word.Text, "^[A-Z]{3}$");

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

    private static string? Counterparty(List<string> text)
    {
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

    /// Walks the table page by page, block by block. A block is a row, or a Kontostand or Total line, or a heading
    /// such as "31.12.16 Preise": lines 11 points apart, with a wider gap (about 21 points) before the next block.
    /// A row's amount may be on any of its lines (under a heading, it is on the second). The table may run over
    /// several pages, each with its own header; a row's text may continue at the top of the next page.
    private sealed class Table
    {
        /// Wider than the gap between a block's lines, narrower than the gap between blocks.
        private const double BlockGap = 16;

        /// The heading under which PostFinance lists its prices.
        private const string PricesHeading = "Preise";

        public PostFinanceKontostand? Opening { get; private set; }
        public PostFinanceKontostand? Closing { get; private set; }
        public PostFinanceTotal? Total { get; private set; }
        public List<RowInProgress> Rows { get; } = [];
        private DateOnly? _date;

        /// The heading the rows since the last date are under, if any.
        private string? _heading;

        public void ReadPage(List<Line> lines, int page)
        {
            var header = lines.FirstOrDefault(IsTableHeader)
                ?? throw Unreadable($"page {page} has no table header, but the closing Kontostand wasn't reached yet");
            var columns = Columns.Of(header);
            // What is above the header is the page's own heading (title, account number, IBAN, page number).
            var blocks = new List<List<Line>>();
            foreach (var line in lines.Where(l => l.Y < header.Y))
                if (blocks.Count > 0 && blocks[^1][^1].Y - line.Y < BlockGap) blocks[^1].Add(line);
                else blocks.Add([line]);
            for (var i = 0; i < blocks.Count; i++)
            {
                if (Closing is not null) return; // whatever follows the closing Kontostand is not the table
                var block = blocks[i].Select(l => (columns.Split(l, page), $"page {page}, line '{l.Text}'")).ToList();
                // A row's first lines may be the last on the page and its amount on the next: those lines are only
                // text, and are carried over to the next page's first block.
                if (i > 0 && i == blocks.Count - 1 && block.All(l => l.Item1 is
                        { Date: "", Credit: "", Debit: "", Valuta: "", Saldo: "" }))
                {
                    _carried = block;
                    return;
                }
                if (i == 0 && _carried is not null)
                {
                    (block, _carried) = ([.. _carried, .. block], null);
                    Block(block, firstOnPage: false);
                }
                else Block(block, firstOnPage: i == 0);
            }
        }

        /// The text-only lines that ended the previous page.
        private List<(Cells, string)>? _carried;

        private void Block(List<(Cells Cells, string Where)> lines, bool firstOnPage)
        {
            var where = lines[0].Where;
            string Joined(Func<Cells, string> cell) =>
                string.Join(' ', lines.Select(l => cell(l.Cells)).Where(c => c.Length > 0));
            var (date, text, credit, debit, valuta, saldo) = (Joined(c => c.Date), Joined(c => c.Text),
                Joined(c => c.Credit), Joined(c => c.Debit), Joined(c => c.Valuta), Joined(c => c.Saldo));
            var hasAmount = credit.Length > 0 || debit.Length > 0;

            if (text == "Kontostand" && !hasAmount && valuta.Length == 0 && date.Length > 0 && saldo.Length > 0)
            {
                var kontostand = new PostFinanceKontostand(Date(date, where), ParseAmount(saldo, where));
                if (Opening is null) Opening = kontostand;
                else Closing = kontostand;
                return;
            }
            if (Opening is null) throw Unreadable($"the table doesn't start with the opening Kontostand ({where})");

            if (text == "Total" && date.Length == 0 && valuta.Length == 0 && saldo.Length == 0)
            {
                if (Total is not null) throw Unreadable($"the table has two Total lines ({where})");
                Total = new PostFinanceTotal(
                    credit.Length > 0 ? ParseAmount(credit, where) : 0,
                    debit.Length > 0 ? ParseAmount(debit, where) : 0);
                return;
            }
            if (Total is not null) throw Unreadable($"the table continues after its Total line ({where})");

            var texts = lines.Select(l => l.Cells.Text).Where(t => t.Length > 0).ToList();
            if (hasAmount)
            {
                if (lines.Count(l => l.Cells.Credit.Length > 0 || l.Cells.Debit.Length > 0) > 1)
                    throw Unreadable($"a row has more than one amount ({where})");
                if (credit.Length > 0 && debit.Length > 0)
                    throw Unreadable($"a row has both a Gutschrift and a Lastschrift ({where})");
                if (texts.Count == 0) throw Unreadable($"a row has an amount but no text ({where})");
                // The date is printed on a day's first row only; a new day ends the heading the rows were under.
                if (date.Length > 0) (_date, _heading) = (Date(date, where), null);
                // A heading goes with the payments under it (PostFinance's prices), not with a credit among them
                // (the interest).
                var heading = debit.Length > 0 ? _heading : null;
                var row = new RowInProgress(
                    _date ?? throw Unreadable($"the first row has no date ({where})"),
                    credit.Length > 0 ? ParseAmount(credit, where) : null,
                    debit.Length > 0 ? ParseAmount(debit, where) : null,
                    saldo.Length > 0 ? ParseAmount(saldo, where) : null,
                    IsPrice: heading == PricesHeading);
                if (heading is not null) row.Text.Add(heading);
                row.Text.AddRange(texts);
                Rows.Add(row);
                return;
            }

            // A date and a word, and nothing else: the heading of the rows that follow, on that day.
            if (lines.Count == 1 && date.Length > 0 && text.Length > 0 && valuta.Length == 0 && saldo.Length == 0)
            {
                (_date, _heading) = (Date(date, where), text);
                return;
            }

            // Otherwise only the rest of the text of the last row, run over onto this page.
            if (!firstOnPage || date.Length > 0 || valuta.Length > 0 || saldo.Length > 0 || Rows.Count == 0
                || texts.Count != lines.Count)
                throw Unreadable($"the table has a line that is neither a row nor part of a row's text ({where})");
            Rows[^1].Text.AddRange(texts);
        }

        private static DateOnly Date(string text, string where) =>
            TryDate(text, "dd.MM.yy", out var date) ? date : throw Unreadable($"'{text}' is not a date ({where})");
    }

    /// <param name="IsPrice">The row is listed under PostFinance's "Preise" heading.</param>
    private sealed record RowInProgress(DateOnly Date, decimal? Credit, decimal? Debit, decimal? Saldo, bool IsPrice)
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

namespace Treasury.Api.Tests.Integrations;

/// Builds a synthetic PostFinance Kontoauszug PDF in the layout used until January 2026, laid out like the real one:
/// the statement's date on the first page's title line, the currency on its own above the IBAN, the table header on
/// every page, right-aligned amounts printed a point below their row's first text line, a date on a day's first row
/// only, and the closing text on the table's last page. Everything in it is invented.
///
/// Dates and amounts are given as the text the statement prints ("01.11.16", "1 000.00"). In a text line, "|"
/// prints the words around it as touching pieces ("E-F|INANCE"), as the real PDF splits some words, and "\t"
/// prints a wide gap ("3030\tBERN"). Pieces next to "|" or "\t" may only use the characters whose width
/// <see cref="SyntheticPdf.ExactWidth"/> knows.
/// <param name="ibanFirst">Prints the IBAN above the account number, as statements from 2018 on do, so the currency
/// is a point above the IBAN instead of the account number.</param>
public sealed class PostFinanceKontoauszugUntil2026(string from = "01.11.2016", string to = "30.11.2016",
    string currency = "CHF", string iban = PostFinanceKontoauszugUntil2026.Iban, bool ibanFirst = false)
{
    /// The IBAN the statement shows unless a test says otherwise (the public example IBAN for Switzerland).
    public const string Iban = "CH9300762011623852957";

    private const double DateLeft = 65.2, TextLeft = 119.1, CreditRight = 354.3, DebitRight = 433.7,
        ValutaRight = 488, SaldoRight = 564.1, HeadingLeft = 354.3, Body = 9.5;

    private readonly List<object> _items = [];
    private string _day = "";

    /// The "Kontostand" line above the first row.
    public PostFinanceKontoauszugUntil2026 Opening(string date, string saldo) =>
        Add(new Line(date, "Kontostand", "", "", "", saldo, Continues: false));

    /// A row of money out. <paramref name="date"/> is null on a row that isn't the first of its day, and
    /// <paramref name="saldo"/> is null on one that isn't the last.
    public PostFinanceKontoauszugUntil2026 Debit(string? date, string amount, string? saldo, params string[] text) =>
        Row(date, "", amount, saldo, text);

    /// A row of money in; see <see cref="Debit"/>.
    public PostFinanceKontoauszugUntil2026 Credit(string? date, string amount, string? saldo, params string[] text) =>
        Row(date, amount, "", saldo, text);

    private PostFinanceKontoauszugUntil2026 Row(string? date, string credit, string debit, string? saldo, string[] text)
    {
        _day = date ?? _day;
        Add(new Line(date ?? "", text[0], credit, debit, _day, saldo ?? "", Continues: false));
        return Text(text[1..]);
    }

    /// A heading with a date and nothing else ("31.12.16 Preise"), above the rows of PostFinance's prices.
    public PostFinanceKontoauszugUntil2026 Heading(string date, string text)
    {
        _day = date;
        return Add(new Line(date, text, "", "", "", "", Continues: false));
    }

    /// A row of money out with its amount on its second line, as the rows under a <see cref="Heading"/> print it.
    public PostFinanceKontoauszugUntil2026 DebitOnSecondLine(string amount, string? saldo, params string[] text)
    {
        Add(new Line("", text[0], "", "", "", "", Continues: false));
        Add(new Line("", text[1], "", amount, _day, saldo ?? "", Continues: true));
        return Text(text[2..]);
    }

    /// A row of money out whose first line is the last on its page, and whose amount is on the next page's first
    /// line (the second line of its text).
    public PostFinanceKontoauszugUntil2026 DebitAcrossPages(string amount, string? saldo, params string[] text)
    {
        Add(new Line("", text[0], "", "", "", "", Continues: false));
        NextPage();
        Add(new Line("", text[1], "", amount, _day, saldo ?? "", Continues: true));
        return Text(text[2..]);
    }

    /// Further lines of the text of the row above: after <see cref="NextPage"/>, a text block that runs over the
    /// page break.
    public PostFinanceKontoauszugUntil2026 Text(params string[] lines)
    {
        foreach (var line in lines) Add(new Line("", line, "", "", "", "", Continues: true));
        return this;
    }

    /// The "Total" line below the last row.
    public PostFinanceKontoauszugUntil2026 Total(string credit, string debit) =>
        Add(new Line("", "Total", credit, debit, "", "", Continues: false));

    /// The "Kontostand" line below the Total line.
    public PostFinanceKontoauszugUntil2026 Closing(string date, string saldo) =>
        Add(new Line(date, "Kontostand", "", "", "", saldo, Continues: false));

    /// Continues the table on a new page.
    public PostFinanceKontoauszugUntil2026 NextPage()
    {
        _items.Add(new PageBreak());
        return this;
    }

    private PostFinanceKontoauszugUntil2026 Add(Line line)
    {
        _items.Add(line);
        return this;
    }

    public byte[] Build()
    {
        var pages = new List<List<PdfText>> { FirstPage() };
        var page = pages[0];
        var y = 409.0;
        var first = true;
        foreach (var item in _items)
        {
            if (item is PageBreak)
            {
                pages.Add(page = LaterPage());
                y = 708;
                first = true;
                continue;
            }
            var line = (Line)item;
            // A row's lines are 11 apart; rows are further apart.
            if (!first) y -= line.Continues ? 11 : 21.5;
            first = false;
            PutText(page, line.Text, y);
            // The amounts sit a point below the row's first text line, the date and Saldo too.
            var cells = y - (line.Text == "Kontostand" || line.Continues ? 0 : 1);
            Put(page, DateLeft, cells, line.Date);
            PutRight(page, CreditRight, cells, line.Credit);
            PutRight(page, DebitRight, cells, line.Debit);
            PutRight(page, ValutaRight, cells, line.Valuta);
            PutRight(page, SaldoRight, cells, line.Saldo);
        }

        // The closing text follows the table on its last page.
        Put(page, 62.4, y - 31, "Bitte überprüfen Sie den Kontoauszug. Ohne Ihren Gegenbericht innert 30 Tagen gilt er als genehmigt.");
        Put(page, 62.4, y - 65, "Freundliche Grüsse");
        Put(page, 62.4, y - 87, "PostFinance AG");

        Put(pages[0], HeadingLeft, 516, "Seite:");
        PutRight(pages[0], 481, 516, $"{1} / {pages.Count}");
        for (var i = 1; i < pages.Count; i++) PutRight(pages[i], 567, 751, $"Seite {i + 1} / {pages.Count}");
        return SyntheticPdf.Write(pages);
    }

    /// The text cell's line: "|" between touching pieces, "\t" before a wide gap.
    private static void PutText(List<PdfText> page, string text, double y)
    {
        var x = TextLeft;
        foreach (var (piece, i) in text.Split('\t').Select((piece, i) => (piece, i)))
        {
            if (i > 0) x += 16;
            foreach (var part in piece.Split('|'))
            {
                Put(page, x, y, part);
                if (piece.Contains('|') || text.Contains('\t')) x += SyntheticPdf.ExactWidth(part, Body);
            }
        }
    }

    private List<PdfText> FirstPage()
    {
        var page = new List<PdfText>();
        Put(page, 62.4, 750, "PostFinance AG");
        Put(page, 283.5, 654, "Frau");
        Put(page, 283.5, 643, "Erika Muster");
        Put(page, 283.5, 632, "Musterstrasse 1");
        Put(page, 283.5, 621, "8000 Zürich");
        Put(page, 62.4, 517, "Privatkonto");
        Put(page, 62.4, 505, $"Kontoauszug {from} - {to}");
        Put(page, HeadingLeft, 505, "Datum:");
        Put(page, 462, 505, "01.12.2016");
        // The currency at the right margin, a point above the heading's next line.
        PutRight(page, 567, 475, currency);
        Put(page, HeadingLeft, ibanFirst ? 464 : 474, "Kontonummer 00-000000-0");
        Put(page, HeadingLeft, ibanFirst ? 474 : 464, $"IBAN {Grouped(iban)}");
        Put(page, HeadingLeft, 453, "BIC POFICHBEXXX");
        TableHeader(page, 431);
        return page;
    }

    private List<PdfText> LaterPage()
    {
        var page = new List<PdfText>();
        Put(page, 62.4, 773, $"Kontoauszug {from} - {to}");
        Put(page, 62.4, 762, "Kontonummer 00-000000-0");
        Put(page, 62.4, 751, $"IBAN {Grouped(iban)}");
        Put(page, HeadingLeft, 751, "Datum: 01.12.2016");
        TableHeader(page, 731);
        return page;
    }

    private static void TableHeader(List<PdfText> page, double y)
    {
        Put(page, DateLeft, y, "Datum");
        Put(page, TextLeft, y, "Text");
        PutRight(page, CreditRight, y, "Gutschrift");
        PutRight(page, DebitRight, y, "Lastschrift");
        PutRight(page, ValutaRight - 1, y, "Valuta");
        PutRight(page, SaldoRight, y, "Saldo");
    }

    private static string Grouped(string iban) => string.Join(' ', iban.Chunk(4).Select(group => new string(group)));

    private static void Put(List<PdfText> page, double x, double y, string text)
    {
        if (text.Length > 0) page.Add(new PdfText(x, y, Body, text));
    }

    private static void PutRight(List<PdfText> page, double right, double y, string text) =>
        Put(page, right - SyntheticPdf.ExactWidth(text, Body), y, text);

    private sealed record PageBreak;

    private sealed record Line(string Date, string Text, string Credit, string Debit, string Valuta, string Saldo,
        bool Continues);
}

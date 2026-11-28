using Treasury.Api.Integrations;

namespace Treasury.Api.Tests.Integrations;

/// Seam 2: the postfinance reader on a Kontoauszug in the layout used until January 2026 (ADR-0012), Source file
/// content in, parsed statement out. The statements are synthetic PDFs built by
/// <see cref="PostFinanceKontoauszugUntil2026"/>; the current layout is <see cref="PostFinanceTests"/>'.
public class PostFinanceUntil2026Tests
{
    private static readonly PostFinanceIntegration Reader = new();

    private static ParsedStatement Read(PostFinanceKontoauszugUntil2026 statement) =>
        Reader.Read(new SourceFileContent("kontoauszug.pdf", statement.Build()));

    private static string ErrorOf(PostFinanceKontoauszugUntil2026 statement) =>
        Assert.Throws<StatementFormatException>(() => Read(statement)).Message;

    private static DateOnly Nov(int day) => new(2016, 11, day);

    /// A statement over two pages with every kind of row.
    private static PostFinanceKontoauszugUntil2026 November() => new PostFinanceKontoauszugUntil2026()
        .Opening("31.10.16", "1 000.00")
        .Debit("01.11.16", "206.40", null,
            "E-F|INANCE 01-7|3398-5", "EXAMPLE HEALTH-", "INSURANCE", "8000 ZURICH", "EXAMPLE HEALTH AG")
        .Debit(null, "80.00", "713.60",
            "BARGELDBEZUG VOM 01.11.2016", "KARTEN NR. XXXX0001", "POSTOMAT: EXAMPLE STATION", "ZURICH")
        .Debit("04.11.16", "165.00", "548.60",
            "E-F|INANCE 01-9|1730-1", "EXAMPLE RAILWAYS", "PASSENGER TRAFFIC", "BERN")
        .NextPage()
        .Credit("25.11.16", "2 000.00", "2 548.60",
            "GIRO AUS ONLINE-S|IC 715", "AUFTRAGGEBER:", "EXAMPLE EMPLOYER AG", "8000 ZURICH", "MITTEILUNGEN:", "SALARY")
        .Debit("28.11.16", "300.00", null,
            "AUFTRAG DEBIT DIRECT", "KUNDENNUMMER 000001", "POSTFINANCE", "KREDITKARTEN", "3030\tBERN")
        .Debit(null, "5.00", "2 243.60", "PREIS FÜR", "KONTOFÜHRUNG 11.2016")
        .Total("2 000.00", "756.40")
        .Closing("30.11.16", "2 243.60");

    [Test]
    public async Task Reads_the_rows_the_iban_and_the_closing_balance_of_the_old_layout()
    {
        var statement = Read(November());

        // Split words are joined and wide gaps are one space; an e-finance payment's payee is the line after it,
        // joined over a hyphen; a cash withdrawal or a direct debit has no counterparty.
        await Assert.That(statement.Rows).IsEquivalentTo(new[]
        {
            new StatementRow(Nov(1), -206.40m, "CHF",
                "E-FINANCE 01-73398-5\nEXAMPLE HEALTH-\nINSURANCE\n8000 ZURICH\nEXAMPLE HEALTH AG",
                "EXAMPLE HEALTH-INSURANCE"),
            new StatementRow(Nov(1), -80.00m, "CHF",
                "BARGELDBEZUG VOM 01.11.2016\nKARTEN NR. XXXX0001\nPOSTOMAT: EXAMPLE STATION\nZURICH"),
            new StatementRow(Nov(4), -165.00m, "CHF",
                "E-FINANCE 01-91730-1\nEXAMPLE RAILWAYS\nPASSENGER TRAFFIC\nBERN", "EXAMPLE RAILWAYS"),
            new StatementRow(Nov(25), 2000.00m, "CHF",
                "GIRO AUS ONLINE-SIC 715\nAUFTRAGGEBER:\nEXAMPLE EMPLOYER AG\n8000 ZURICH\nMITTEILUNGEN:\nSALARY",
                "EXAMPLE EMPLOYER AG"),
            new StatementRow(Nov(28), -300.00m, "CHF",
                "AUFTRAG DEBIT DIRECT\nKUNDENNUMMER 000001\nPOSTFINANCE\nKREDITKARTEN\n3030 BERN"),
            new StatementRow(Nov(28), -5.00m, "CHF", "PREIS FÜR\nKONTOFÜHRUNG 11.2016", "PostFinance")
            {
                SuggestedTags = ["fee"],
            },
        });
        await Assert.That(statement.AccountIdentifiers).IsEquivalentTo([PostFinanceKontoauszugUntil2026.Iban]);
        await Assert.That(statement.ClosingBalance).IsEqualTo(new ClosingBalance(Nov(30), 2243.60m));
    }

    [Test]
    public async Task Payments_under_the_preise_heading_are_prices_and_the_interest_among_them_is_not()
    {
        var statement = Read(new PostFinanceKontoauszugUntil2026("01.12.2016", "31.12.2016")
            .Opening("30.11.16", "100.00")
            .Debit("12.12.16", "10.00", "90.00", "E-F|INANCE 01-1|2345-6", "EXAMPLE SHOP")
            .Heading("31.12.16", "Preise")
            .DebitOnSecondLine("2.00", null, "KARTE NR. XXXX0001", "FÜR BARGELDBEZUG AM BANCOMAT", "IM INLAND")
            .DebitOnSecondLine("2.00", null, "E-FINANCE KONTO: 00-000000-0", "FÜR GIRO INTERNATIONAL")
            .Credit(null, "0.45", "86.45", "ZINSABSCHLUSS 010116 - 311216")
            .Total("0.45", "14.00")
            .Closing("31.12.16", "86.45"));

        var dec31 = new DateOnly(2016, 12, 31);
        await Assert.That(statement.Rows.Skip(1)).IsEquivalentTo(new[]
        {
            new StatementRow(dec31, -2.00m, "CHF",
                "Preise\nKARTE NR. XXXX0001\nFÜR BARGELDBEZUG AM BANCOMAT\nIM INLAND", "PostFinance")
            {
                SuggestedTags = ["fee"],
            },
            new StatementRow(dec31, -2.00m, "CHF",
                "Preise\nE-FINANCE KONTO: 00-000000-0\nFÜR GIRO INTERNATIONAL", "PostFinance")
            {
                SuggestedTags = ["fee"],
            },
            new StatementRow(dec31, 0.45m, "CHF", "ZINSABSCHLUSS 010116 - 311216"),
        });
    }

    [Test]
    public async Task A_row_whose_first_line_ends_a_page_and_whose_amount_is_on_the_next_is_one_row()
    {
        var statement = Read(new PostFinanceKontoauszugUntil2026("01.04.2017", "30.04.2017")
            .Opening("31.03.17", "100.00")
            .Heading("30.04.17", "Preise")
            .DebitOnSecondLine("2.00", null, "KARTE NR. XXXX0001", "FÜR BARGELDBEZUG AM BANCOMAT", "IM INLAND")
            .DebitAcrossPages("0.00", "98.00", "UEBRIGE: 00-000000-0", "FÜR DIE KONTOFÜHRUNG", "PRIVATKONTO")
            .Total("0.00", "2.00")
            .Closing("30.04.17", "98.00"));

        var last = statement.Rows[^1];
        await Assert.That(statement.Rows).Count().IsEqualTo(2);
        await Assert.That(last.Description).IsEqualTo("Preise\nUEBRIGE: 00-000000-0\nFÜR DIE KONTOFÜHRUNG\nPRIVATKONTO");
        await Assert.That((last.Amount, last.Counterparty)).IsEqualTo((0.00m, "PostFinance"));
        await Assert.That(last.SuggestedTags).IsEquivalentTo(["fee"]);
    }

    [Test]
    public async Task The_currency_is_the_one_printed_above_the_iban()
    {
        var statement = Read(new PostFinanceKontoauszugUntil2026(currency: "EUR")
            .Opening("31.10.16", "50.00")
            .Debit("02.11.16", "10.00", "40.00", "E-F|INANCE 01-1|2345-6", "EXAMPLE SHOP")
            .Total("0.00", "10.00")
            .Closing("30.11.16", "40.00"));

        await Assert.That(statement.Rows.Single().Currency).IsEqualTo("EUR");
    }

    [Test]
    public async Task The_currency_and_iban_are_read_when_the_currency_is_printed_beside_the_iban()
    {
        var statement = Read(new PostFinanceKontoauszugUntil2026("01.04.2018", "30.04.2018", ibanFirst: true)
            .Opening("31.03.18", "50.00")
            .Debit("02.04.18", "10.00", "40.00", "ESR", "01-12345-6", "Example Shop")
            .Total("0.00", "10.00")
            .Closing("30.04.18", "40.00"));

        await Assert.That(statement.Rows.Single().Currency).IsEqualTo("CHF");
        await Assert.That(statement.AccountIdentifiers).IsEquivalentTo([PostFinanceKontoauszugUntil2026.Iban]);
    }

    [Test]
    public async Task Rejects_an_old_statement_whose_printed_saldo_doesnt_follow_from_the_rows()
    {
        var error = ErrorOf(new PostFinanceKontoauszugUntil2026()
            .Opening("31.10.16", "100.00")
            .Debit("02.11.16", "10.00", "95.00", "E-F|INANCE 01-1|2345-6", "EXAMPLE SHOP")
            .Total("0.00", "10.00")
            .Closing("30.11.16", "90.00"));

        await Assert.That(error).Contains("give a balance of 90.00 CHF, but the statement says 95.00 CHF");
        await Assert.That(error).Contains("Nothing was imported.");
    }

    [Test]
    public async Task An_old_text_block_that_runs_over_a_page_break_stays_one_row()
    {
        var statement = Read(new PostFinanceKontoauszugUntil2026()
            .Opening("31.10.16", "100.00")
            .Debit("02.11.16", "10.00", "90.00", "E-F|INANCE 01-1|2345-6", "EXAMPLE SHOP")
            .NextPage()
            .Text("8000 ZURICH")
            .Total("0.00", "10.00")
            .Closing("30.11.16", "90.00"));

        await Assert.That(statement.Rows.Single().Description)
            .IsEqualTo("E-FINANCE 01-12345-6\nEXAMPLE SHOP\n8000 ZURICH");
    }
}

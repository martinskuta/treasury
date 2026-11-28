# PostFinance is read from the Kontoauszug PDF, not from camt.053

The `postfinance` Integration was first built on the camt.053 reader shared with TKB, before anyone had a real PostFinance export. It turned out that PostFinance does not offer camt.053 for the Family's private account, so that path could never be used. The document PostFinance does deliver every month is the **Kontoauszug** PDF, so the `postfinance` Integration reads that PDF and nothing else; its camt.053 reading is removed. TKB keeps camt.053.

Reading a PDF is fragile, so the reader follows ADR-0010 and trusts nothing it can't verify. A file is rejected unless the opening Kontostand plus the rows equals the closing Kontostand, the Gutschrift and Lastschrift sums equal the printed Total, and every printed Saldo equals the running balance at its row. The Saldo is printed once per booking date, not per row, so it is the only figure that catches an amount read into the wrong row.

## Considered options

- **Keeping camt.053 alongside the PDF** under the same key, or the PDF under a second key: rejected, for the reason ADR-0010 gives for Revolut's CSV. The PDF has no reference, so the same payment read from two formats would have to be proven identical row by row, and a reader nobody can use would be maintained.
- **Using the references the PDF prints** (`TRANSAKTIONS-ID`, `SENDER REFERENZ`, `REFERENZEN`) as the bank reference: rejected. Only some kinds of row have one (TWINT purchases and fees have none), so one Account would find duplicates in two different ways. They stay in the description, where they make those rows unique anyway.

## Consequences

- PostFinance Transactions have no bank reference; duplicates are found by date, amount and description.
- The description is the statement's text block as printed, line by line; wrapped words are not rejoined. The counterparty is filled only where the statement labels it (`ZAHLUNGSEMPFÄNGER:`, `ABSENDER:`, `AUFTRAGGEBER:`) or its position is fixed (TWINT), and is empty otherwise.
- The reader depends on PostFinance's PDF layout and on German. When the layout changes, imports fail loudly with a reconciliation error; they do not import wrong numbers.
- Only the Kontoauszug is read. The credit-card invoice and other PostFinance documents are rejected.
- Statements up to January 2026 have an older layout (still served for past months when downloaded now), read by a
  second reader of their own rather than by making one reader tolerate both. Each reader returns the same statement,
  and owns everything layout-specific: the description, the counterparty and which rows are PostFinance's prices.
  The Integration recognises the layout from the first page's heading and hands the file to exactly one reader, then
  runs the same checks on either. The old reader can be removed on its own once those statements are no longer
  needed.
- The old layout's PDF splits some words into touching pieces ("E-F" "INANCE"); its reader joins them, so its
  descriptions read like the current ones. For an e-finance payment it takes the line after "E-FINANCE …" as the
  counterparty, as that layout doesn't label it. That layout lists PostFinance's prices under a dated "Preise"
  heading, with each price's amount on its second line, so its reader tells rows apart by the gap between them
  rather than by the line with the amount; a payment under the heading is a price, a credit (the interest) is not.
- The real statements hold personal data and are never committed; tests build synthetic PDFs.

using DocumentProcessor.Domain.Documents;

namespace DocumentProcessor.Domain.Tests.Documents;

public sealed class DocumentFinancialRulesTests
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void Payable_total_allows_at_most_two_minor_units(int extraCents, bool mismatch)
    {
        var document = DiscountedInvoice() with { Total = 108.90m + extraCents / 100m };

        var issues = DocumentFinancialRules.Check(document);

        if (mismatch)
            Assert.Equal("total_mismatch", Assert.Single(issues).Code);
        else
            Assert.Empty(issues);
    }

    [Fact]
    public void Discounted_invoice_still_checks_the_sum_of_line_taxes()
    {
        var document = DiscountedInvoice() with
        {
            Lines = [new DocumentLine("Service", 1m, 100m, 21m, 100m, TaxAmount: 21m)],
        };

        var issues = DocumentFinancialRules.Check(document);

        Assert.Equal("line_tax_sum_mismatch", Assert.Single(issues).Code);
    }

    private static DocumentAnalysis DiscountedInvoice() => new(
        DocumentType.Invoice, "Example", null, null, null, "A-1",
        new DateOnly(2026, 12, 1), null, "EUR", 90m, 18.90m, 108.90m,
        [new DocumentLine("Service", 1m, 100m, 21m, 100m, TaxAmount: 18.90m)],
        [])
    {
        HeaderDiscount = new DocumentAdjustment(10m, 10m),
        VatBreakdown = [new DocumentTaxBreakdown(90m, 21m, 18.90m)],
    };
}

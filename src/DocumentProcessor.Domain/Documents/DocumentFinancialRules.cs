using System.Globalization;

namespace DocumentProcessor.Domain.Documents;

public sealed class DocumentFinancialRules
{
    private readonly int minorUnits;
    private readonly decimal tolerance;
    private readonly List<ValidationIssue> issues = [];

    private DocumentFinancialRules(int minorUnits)
    {
        this.minorUnits = minorUnits;
        tolerance = CurrencyMinorUnitCatalog.GetTolerance(minorUnits);
    }

    public static IReadOnlyList<ValidationIssue> Check(DocumentAnalysis document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!HasFinancialData(document))
            return [];

        if (document.Currency is null && !RequiresAmounts(document))
        {
            return [new ValidationIssue("missing_currency", "Currency is required to validate monetary amounts.",
                ValidationSeverity.Warning) { Field = "currency" }];
        }

        // Missing required fields and unsupported codes were reported during normalization.
        if (document.Currency is null || !CurrencyMinorUnitCatalog.TryGetMinorUnit(document.Currency, out var scale))
            return [];

        var rules = new DocumentFinancialRules(scale);
        rules.Validate(document);
        return rules.issues;
    }

    private static bool RequiresAmounts(DocumentAnalysis document) =>
        document.DocumentType is DocumentType.Invoice or DocumentType.Quote;

    private void Validate(DocumentAnalysis document)
    {
        CheckPrecision(document);
        CheckNegativeAmounts(document);

        try
        {
            var requiresAmounts = RequiresAmounts(document);
            var hasHeaderDiscount = document.HeaderDiscount is not null;
            for (var index = 0; index < document.Lines.Count; index++)
                ValidateLine(document.Lines[index], index + 1, requiresAmounts, hasHeaderDiscount);

            ValidateSubtotal(document);
            ValidateBreakdown(document.VatBreakdown, "vatBreakdown");
            ValidateBreakdown(document.Surcharges, "surcharges");
            ValidateBreakdown(document.Withholdings, "withholdings");
            ValidateTaxTotal(document);
            ValidatePayableTotal(document);
        }
        catch (OverflowException)
        {
            Flag("amount_out_of_range", "A monetary calculation exceeded the supported decimal range.");
        }
    }

    private void ValidateLine(DocumentLine line, int number, bool requiresAmounts, bool hasHeaderDiscount)
    {
        var gross = line.Quantity * line.UnitPrice;
        ValidateAdjustment(line.Discount, $"lines[{number}].discount", number, gross);

        if (line.Quantity is < 0)
            Flag("negative_quantity", "Line quantity is negative.", "quantity", number);

        if (line.TaxRate is < 0 or > 100)
            Flag("invalid_tax_rate", "Line tax rate is outside the expected 0 to 100 percent range.", "taxRate", number);

        if (gross is null || line.LineTotal is null)
        {
            if (requiresAmounts)
                Flag("incomplete_line_amount", "Line quantity, unit price, or net amount is missing.", "lineTotal", number);
            return;
        }

        if (line.Discount is { Amount: null })
            return;

        var expected = Round(gross.Value - (line.Discount?.Amount ?? 0m));
        if (Math.Abs(expected - line.LineTotal.Value) > tolerance)
        {
            Flag("line_total_mismatch",
                $"Quantity × unit price minus discount does not match net line amount ({Format(expected)} vs {Format(line.LineTotal.Value)}).",
                "lineTotal", number);
        }

        ValidateLineTax(line, number, requiresAmounts, hasHeaderDiscount);
    }

    private void ValidateLineTax(DocumentLine line, int number, bool requiresAmounts, bool hasHeaderDiscount)
    {
        if (line.TaxRate is null)
        {
            if (line.TaxAmount is not null)
                Flag("missing_line_tax_rate", "Line tax rate is missing.", "taxRate", number);
            return;
        }

        if (line.TaxAmount is null)
        {
            if (requiresAmounts)
                Flag("missing_line_tax_amount", "Line tax amount is missing.", "taxAmount", number);
            return;
        }

        // A document-wide discount changes the tax base. Reconcile VAT at document level instead.
        if (hasHeaderDiscount || line.LineTotal is null)
            return;

        var expected = Round(line.LineTotal.Value * line.TaxRate.Value / 100m);
        if (Math.Abs(expected - line.TaxAmount.Value) > tolerance)
            Flag("line_tax_mismatch", "Line tax amount does not match its rate and net base.", "taxAmount", number);
    }

    private void ValidateSubtotal(DocumentAnalysis document)
    {
        var lines = document.Lines;
        if (lines.Count == 0 || lines.Any(line => line.LineTotal is null))
        {
            ValidateAdjustment(document.HeaderDiscount, "headerDiscount", null, null);
            return;
        }

        var lineSum = lines.Sum(line => line.LineTotal!.Value);
        ValidateAdjustment(document.HeaderDiscount, "headerDiscount", null, lineSum);
        if (document.Subtotal is null || document.HeaderDiscount is { Amount: null })
            return;

        var expected = Round(lineSum - (document.HeaderDiscount?.Amount ?? 0m));
        if (Math.Abs(expected - document.Subtotal.Value) > tolerance)
        {
            Flag("subtotal_mismatch",
                $"Net line amounts minus header discount do not match subtotal ({Format(expected)} vs {Format(document.Subtotal.Value)}).",
                "subtotal");
        }
    }

    private void ValidateAdjustment(
        DocumentAdjustment? adjustment,
        string field,
        int? lineIndex,
        decimal? baseAmount)
    {
        if (adjustment is null)
            return;

        if (adjustment.Amount is null)
            Flag("incomplete_discount", "Discount amount is missing.", $"{field}.amount", lineIndex);

        if (adjustment.Rate is null)
            Flag("discount_rate_unavailable", "Discount rate could not be verified.", $"{field}.rate", lineIndex);
        else if (adjustment.Amount is not null && baseAmount is null)
            Flag("discount_base_unavailable", "Discount could not be checked because its base is incomplete.", field, lineIndex);
        else if (adjustment.Amount is not null && baseAmount is not null)
        {
            var expected = Round(baseAmount.Value * adjustment.Rate.Value / 100m);
            if (Math.Abs(expected - adjustment.Amount.Value) > tolerance)
                Flag("discount_mismatch", "Discount amount does not match its rate and base.", field, lineIndex);
        }

        if (adjustment.Amount is < 0 || adjustment.Rate is < 0 or > 100)
            Flag("invalid_discount", "Discount amount or rate is outside the expected range.", field, lineIndex);
    }

    private void ValidateBreakdown(IReadOnlyList<DocumentTaxBreakdown> entries, string field)
    {
        for (var index = 0; index < entries.Count; index++)
        {
            var item = entries[index]!;
            if (item.Base is null || item.Rate is null || item.Amount is null)
            {
                Flag("incomplete_tax_breakdown", "Tax base, rate, or amount is missing.", field, index + 1);
                continue;
            }

            if (item.Base < 0 || item.Rate < 0 || item.Rate > 100 || item.Amount < 0)
                Flag("invalid_tax_breakdown", "Tax breakdown contains a negative amount or invalid rate.", field, index + 1);

            var expected = Round(item.Base.Value * item.Rate.Value / 100m);
            if (Math.Abs(expected - item.Amount.Value) > tolerance)
                Flag("tax_breakdown_mismatch", "Tax amount does not match its rate and base.", field, index + 1);
        }
    }

    private void ValidateTaxTotal(DocumentAnalysis document)
    {
        if (document.VatBreakdown.Count == 0 && document.TaxTotal is > 0)
            Flag("missing_vat_breakdown", "VAT breakdown is required to verify a non-zero VAT total.", "vatBreakdown");

        if (document.TaxTotal is null)
            return;

        if (document.VatBreakdown.Count > 0 && document.VatBreakdown.All(item => item.Amount is not null))
        {
            var expected = Round(document.VatBreakdown.Sum(item => item.Amount!.Value));
            if (Math.Abs(expected - document.TaxTotal.Value) > tolerance)
                Flag("vat_total_mismatch", "VAT breakdown amounts do not match tax total.", "taxTotal");
        }

        if (document.Subtotal is not null && document.VatBreakdown.Count > 0 &&
            document.VatBreakdown.All(item => item.Base is not null))
        {
            var vatBases = Round(document.VatBreakdown.Sum(item => item.Base!.Value));
            if (Math.Abs(vatBases - document.Subtotal.Value) > tolerance)
                Flag("vat_base_mismatch", "VAT breakdown bases do not match subtotal.", "vatBreakdown");
        }

        if (document.Lines.Count > 0 && document.Lines.All(line => line.TaxAmount is not null))
        {
            var lineTaxes = Round(document.Lines.Sum(line => line.TaxAmount!.Value));
            if (Math.Abs(lineTaxes - document.TaxTotal.Value) > tolerance)
                Flag("line_tax_sum_mismatch", "Line tax amounts do not match tax total.", "taxTotal");
        }
    }

    private void ValidatePayableTotal(DocumentAnalysis document)
    {
        if (document.Subtotal is null || document.TaxTotal is null || document.Total is null ||
            document.Surcharges.Any(item => item.Amount is null) ||
            document.Withholdings.Any(item => item.Amount is null))
            return;

        var surchargeTotal = document.Surcharges.Sum(item => item.Amount!.Value);
        var withholdingTotal = document.Withholdings.Sum(item => item.Amount!.Value);
        var expected = Round(
            document.Subtotal.Value + document.TaxTotal.Value + surchargeTotal - withholdingTotal);

        if (Math.Abs(expected - document.Total.Value) > tolerance)
        {
            Flag(
                "total_mismatch",
                $"Subtotal + VAT + surcharges − withholdings do not match total ({Format(expected)} vs {Format(document.Total.Value)}).",
                "total");
        }
    }

    private void CheckPrecision(DocumentAnalysis document)
    {
        CheckPrecision(document.Subtotal, "subtotal");
        CheckPrecision(document.TaxTotal, "taxTotal");
        CheckPrecision(document.Total, "total");
        CheckPrecision(document.HeaderDiscount?.Amount, "headerDiscount.amount");
        for (var index = 0; index < document.Lines.Count; index++)
        {
            CheckPrecision(document.Lines[index].LineTotal, "lineTotal", index + 1);
            CheckPrecision(document.Lines[index].TaxAmount, "taxAmount", index + 1);
            CheckPrecision(document.Lines[index].Discount?.Amount, "discount.amount", index + 1);
        }

        CheckBreakdownPrecision(document.VatBreakdown, "vatBreakdown");
        CheckBreakdownPrecision(document.Surcharges, "surcharges");
        CheckBreakdownPrecision(document.Withholdings, "withholdings");
    }

    private void CheckBreakdownPrecision(
        IReadOnlyList<DocumentTaxBreakdown> entries,
        string field)
    {
        for (var index = 0; index < entries.Count; index++)
        {
            CheckPrecision(entries[index].Base, $"{field}.base", index + 1);
            CheckPrecision(entries[index].Amount, $"{field}.amount", index + 1);
        }
    }

    private void CheckPrecision(decimal? amount, string field, int? lineIndex = null)
    {
        if (amount is not null && Round(amount.Value) != amount.Value)
            Flag("excess_currency_precision", "Amount has more fractional digits than the currency permits.", field, lineIndex);
    }

    private void CheckNegativeAmounts(DocumentAnalysis document)
    {
        if (document.Total is < 0 || document.Subtotal is < 0 || document.TaxTotal is < 0)
            Flag("negative_amount", "One or more document totals are negative and require review.", "total");

        for (var index = 0; index < document.Lines.Count; index++)
        {
            if (document.Lines[index].LineTotal < 0 || document.Lines[index].TaxAmount < 0)
                Flag("negative_line_amount", "A line amount is negative and requires review.", "lineTotal", index + 1);
        }
    }

    private static bool HasFinancialData(DocumentAnalysis document) =>
        document.Subtotal is not null || document.TaxTotal is not null || document.Total is not null ||
        document.HeaderDiscount is not null || document.VatBreakdown.Count > 0 ||
        document.Surcharges.Count > 0 || document.Withholdings.Count > 0 ||
        document.Lines.Any(line => line.Quantity is not null || line.UnitPrice is not null ||
                          line.LineTotal is not null || line.TaxAmount is not null || line.Discount is not null);

    private decimal Round(decimal amount) => CurrencyMinorUnitCatalog.Round(amount, minorUnits);

    private static string Format(decimal amount) => amount.ToString("0.####", CultureInfo.InvariantCulture);

    private void Flag(string code, string message, string? field = null, int? lineIndex = null) =>
        issues.Add(new ValidationIssue(code, message, ValidationSeverity.Warning)
        {
            Field = field,
            LineIndex = lineIndex,
        });
}

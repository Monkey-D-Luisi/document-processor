using System.Globalization;
using DocumentProcessor.Application.Documents.Analysis.Exceptions;
using DocumentProcessor.Application.Documents.Analysis.Models;
using DocumentProcessor.Domain.Documents;

namespace DocumentProcessor.Application.Documents.Analysis.Services;

public static class DocumentAnalysisPolicy
{
    private const int MaximumLines = 100;
    private const int MaximumSignals = 50;

    public static DocumentAnalysis Build(DocumentAnalysisCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ValidateContract(candidate);

        var issues = new List<ValidationIssue>();
        var documentType = ParseDocumentType(candidate.DocumentType);
        var issueDate = ParseDate(candidate.IssueDate, "issueDate", issues);
        var dueDate = ParseDate(candidate.DueDate, "dueDate", issues);
        var currency = NormalizeCurrency(candidate.Currency, issues);

        if (issueDate is not null && dueDate is not null && dueDate < issueDate)
            AddIssue(issues, "due_date_before_issue_date", "Due date precedes issue date.", "dueDate");

        AddModelSignals(candidate, issues);
        AddRequiredFieldChecks(candidate, documentType, issues);

        var lines = candidate.Lines
            .Select((line, index) => ToDomainLine(line!, index + 1, issues))
            .ToArray();

        var analysis = new DocumentAnalysis(
            documentType,
            Clean(candidate.SupplierName),
            Clean(candidate.SupplierTaxId),
            Clean(candidate.CustomerName),
            Clean(candidate.CustomerTaxId),
            Clean(candidate.DocumentNumber),
            issueDate,
            dueDate,
            currency,
            candidate.Subtotal,
            candidate.TaxTotal,
            candidate.Total,
            lines,
            issues)
        {
            HeaderDiscount = ToDomainAdjustment(candidate.HeaderDiscount),
            VatBreakdown = ToDomainBreakdown(candidate.VatBreakdown),
            Surcharges = ToDomainBreakdown(candidate.Surcharges),
            Withholdings = ToDomainBreakdown(candidate.Withholdings),
        };

        // Financial rules see only the normalized document, never the provider response.
        return analysis with { Issues = [.. issues, .. DocumentFinancialRules.Check(analysis)] };
    }

    private static void ValidateContract(DocumentAnalysisCandidate candidate)
    {
        const string message = "The model returned data outside the extraction contract.";
        if (string.IsNullOrWhiteSpace(candidate.DocumentType) || candidate.DocumentType.Length > 32)
            throw new DocumentAnalysisException(message);

        if (Exceeds(candidate.SupplierName, 300) || Exceeds(candidate.SupplierTaxId, 50) ||
            Exceeds(candidate.CustomerName, 300) || Exceeds(candidate.CustomerTaxId, 50) ||
            Exceeds(candidate.DocumentNumber, 100) || Exceeds(candidate.IssueDate, 10) ||
            Exceeds(candidate.DueDate, 10) || Exceeds(candidate.Currency, 3))
            throw new DocumentAnalysisException(message);

        ValidateEntries(candidate.Lines, MaximumLines);
        ValidateEntries(candidate.UncertainFields, MaximumSignals);
        ValidateEntries(candidate.Warnings, MaximumSignals);
        ValidateEntries(candidate.VatBreakdown, MaximumSignals);
        ValidateEntries(candidate.Surcharges, MaximumSignals);
        ValidateEntries(candidate.Withholdings, MaximumSignals);

        if (candidate.Lines.Any(line => Exceeds(line!.Description, 500)) ||
            candidate.UncertainFields.Any(value => value.Length > 100) ||
            candidate.Warnings.Any(value => value.Length > 500))
            throw new DocumentAnalysisException(message);

        static void ValidateEntries<T>(IReadOnlyList<T>? entries, int maximum)
        {
            if (entries is null || entries.Count > maximum || entries.Any(entry => entry is null))
                throw new DocumentAnalysisException(message);
        }
    }

    private static DocumentType ParseDocumentType(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "invoice" => DocumentType.Invoice,
            "delivery_note" => DocumentType.DeliveryNote,
            "quote" => DocumentType.Quote,
            _ => DocumentType.Unknown,
        };

    private static DateOnly? ParseDate(
        string? value,
        string field,
        ICollection<ValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (DateOnly.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed))
            return parsed;

        AddIssue(issues, "invalid_date", $"{field} is not a valid ISO date.", field);
        return null;
    }

    private static string? NormalizeCurrency(
        string? currency,
        ICollection<ValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(currency))
            return null;

        var normalized = currency.Trim().ToUpperInvariant();
        if (normalized.Length != 3 || normalized.Any(value => value is < 'A' or > 'Z'))
        {
            AddIssue(issues, "invalid_currency", "Currency must be a three-letter ISO 4217 code.", "currency");
        }
        else if (!CurrencyMinorUnitCatalog.TryGetMinorUnit(normalized, out _))
        {
            AddIssue(issues, "unsupported_currency", "Currency is not present in the supported ISO 4217 snapshot.", "currency");
        }

        return normalized;
    }

    private static void AddModelSignals(
        DocumentAnalysisCandidate candidate,
        ICollection<ValidationIssue> issues)
    {
        foreach (var field in candidate.UncertainFields
                     .Where(value => !string.IsNullOrWhiteSpace(value))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AddIssue(issues, "uncertain_field", $"The model marked '{field.Trim()}' as uncertain.", field.Trim());
        }

        foreach (var warning in candidate.Warnings
                     .Where(value => !string.IsNullOrWhiteSpace(value))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AddIssue(issues, "model_warning", warning.Trim());
        }
    }

    private static void AddRequiredFieldChecks(
        DocumentAnalysisCandidate candidate,
        DocumentType documentType,
        ICollection<ValidationIssue> issues)
    {
        if (documentType == DocumentType.Unknown)
        {
            AddIssue(
                issues,
                "unknown_document_type",
                "The document could not be classified as invoice, delivery note, or quote.",
                "documentType");
            return;
        }

        Require(candidate.SupplierName, "supplierName", issues);
        Require(candidate.DocumentNumber, "documentNumber", issues);
        Require(candidate.IssueDate, "issueDate", issues);

        if (documentType is not (DocumentType.Invoice or DocumentType.Quote))
            return;

        Require(candidate.Currency, "currency", issues);
        Require(candidate.Subtotal, "subtotal", issues);
        Require(candidate.TaxTotal, "taxTotal", issues);
        Require(candidate.Total, "total", issues);

        if (candidate.Lines.Count == 0)
            AddIssue(issues, "missing_lines", "No line items were extracted for this financial document.", "lines");
    }

    private static DocumentLine ToDomainLine(
        DocumentLineCandidate candidate,
        int lineIndex,
        ICollection<ValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(candidate.Description))
            AddIssue(issues, "missing_line_description", "Line description is missing.", "description", lineIndex);

        return new DocumentLine(
            Clean(candidate.Description) ?? string.Empty,
            candidate.Quantity,
            candidate.UnitPrice,
            candidate.TaxRate,
            candidate.LineTotal,
            ToDomainAdjustment(candidate.Discount),
            candidate.TaxAmount);
    }

    private static DocumentAdjustment? ToDomainAdjustment(DocumentAdjustmentCandidate? adjustment) =>
        adjustment is null ? null : new DocumentAdjustment(adjustment.Rate, adjustment.Amount);

    private static IReadOnlyList<DocumentTaxBreakdown> ToDomainBreakdown(
        IReadOnlyList<DocumentTaxBreakdownCandidate?> values) =>
        values.Select(item => new DocumentTaxBreakdown(item!.Base, item.Rate, item.Amount)).ToArray();

    private static void Require(string? value, string field, ICollection<ValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(value))
            AddIssue(issues, "missing_required_field", $"Expected field '{field}' was not found.", field);
    }

    private static void Require(decimal? value, string field, ICollection<ValidationIssue> issues)
    {
        if (value is null)
            AddIssue(issues, "missing_required_field", $"Expected field '{field}' was not found.", field);
    }

    private static void AddIssue(
        ICollection<ValidationIssue> issues,
        string code,
        string message,
        string? field = null,
        int? lineIndex = null) =>
        issues.Add(new ValidationIssue(code, message, ValidationSeverity.Warning)
        {
            Field = field,
            LineIndex = lineIndex,
        });

    private static bool Exceeds(string? value, int maximum) => value is not null && value.Length > maximum;

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

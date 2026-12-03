using System.ComponentModel.DataAnnotations;

namespace FijiAccounts.Web.Data;

public enum FijiTaxType
{
    CorporateIncomeTax,
    FringeBenefitsTax,
    ProvisionalTax,
    VatForm5InputSchedule,
    PayeFnpfFnuHandover,
    WithholdingTax,
    ResidentInterestWithholdingTax,
    CapitalGainsTax,
    ConditionalLevy,
    TourismServiceTax
}

public enum FijiTaxFilingStatus
{
    Draft,
    AwaitingPractitionerReview,
    ChangesRequested,
    PractitionerApproved,
    ReadyForExternalFiling,
    FiledExternally,
    PaidExternally
}

public enum FijiTaxScheduleLineKind
{
    LedgerAccount,
    TaxAdjustment,
    FringeBenefit,
    ContractServicePayment,
    VatInputInvoice,
    VatInputCredit,
    PayrollPayRun,
    FnuLevy,
    WithholdingPayment,
    InterestPayment,
    CapitalDisposal,
    ConditionalLevyBase,
    TourismServiceTaxCollected
}

/// <summary>
/// Organisation-specific evidence that an effective-dated Fiji tax rule pack has
/// been reviewed by an engaged practitioner. Approval never means that a return
/// has been filed with an authority.
/// </summary>
public sealed class FijiTaxRuleApproval
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganisationId { get; set; }
    public Organisation Organisation { get; set; } = null!;
    public FijiTaxType TaxType { get; set; }
    [MaxLength(80)] public required string RuleVersion { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    [MaxLength(2000)] public required string ParametersJson { get; set; }
    [MaxLength(2000)] public required string SourceUrlsJson { get; set; }
    public DateTimeOffset ReviewedAt { get; set; } = DateTimeOffset.UtcNow;
    [MaxLength(450)] public required string ReviewedByUserId { get; set; }
    [MaxLength(120)] public required string ReviewReference { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    [MaxLength(450)] public string? RevokedByUserId { get; set; }
    [MaxLength(500)] public string? RevocationReason { get; set; }
    public List<FijiTaxFiling> Filings { get; set; } = [];
}

public sealed class FijiTaxFiling
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganisationId { get; set; }
    public Organisation Organisation { get; set; } = null!;
    public FijiTaxType TaxType { get; set; }
    public DateOnly PeriodStart { get; set; }
    public DateOnly PeriodEnd { get; set; }
    public DateOnly DueDate { get; set; }
    public FijiTaxFilingStatus Status { get; set; } = FijiTaxFilingStatus.Draft;
    public Guid? RuleApprovalId { get; set; }
    public FijiTaxRuleApproval? RuleApproval { get; set; }
    [MaxLength(80)] public string? RuleVersion { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal TaxableAmount { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal CreditsAmount { get; set; }
    public decimal NetAmount { get; set; }
    [MaxLength(8000)] public string CalculationJson { get; set; } = "{}";
    [MaxLength(64)] public string? SourceSha256 { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    [MaxLength(450)] public required string CreatedByUserId { get; set; }
    public DateTimeOffset? PreparedAt { get; set; }
    [MaxLength(450)] public string? PreparedByUserId { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    [MaxLength(450)] public string? ReviewedByUserId { get; set; }
    [MaxLength(120)] public string? ReviewReference { get; set; }
    [MaxLength(1000)] public string? ReviewNotes { get; set; }
    public DateTimeOffset? ReadyAt { get; set; }
    [MaxLength(450)] public string? ReadyByUserId { get; set; }
    public DateTimeOffset? FiledExternallyAt { get; set; }
    [MaxLength(450)] public string? FiledExternallyByUserId { get; set; }
    [MaxLength(160)] public string? ExternalFilingReference { get; set; }
    public DateTimeOffset? PaidExternallyAt { get; set; }
    [MaxLength(450)] public string? PaidExternallyByUserId { get; set; }
    [MaxLength(160)] public string? ExternalPaymentReference { get; set; }
    public List<FijiTaxScheduleLine> ScheduleLines { get; set; } = [];
}

/// <summary>
/// A filing schedule snapshot. Manual lines may be edited only while the filing
/// is a draft; derived lines are rebuilt from the ledger, VAT and payroll sources.
/// </summary>
public sealed class FijiTaxScheduleLine
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid FijiTaxFilingId { get; set; }
    public FijiTaxFiling FijiTaxFiling { get; set; } = null!;
    public FijiTaxScheduleLineKind Kind { get; set; }
    public DateOnly TransactionDate { get; set; }
    [MaxLength(160)] public string? CounterpartyName { get; set; }
    [MaxLength(32)] public string? CounterpartyTin { get; set; }
    [MaxLength(160)] public string? Reference { get; set; }
    [MaxLength(500)] public required string Description { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal TaxableAmount { get; set; }
    public decimal Rate { get; set; }
    public decimal TaxAmount { get; set; }
    public bool IsExempt { get; set; }
    public bool IsManual { get; set; }
    [MaxLength(80)] public string? SourceType { get; set; }
    [MaxLength(80)] public string? SourceId { get; set; }
    [MaxLength(2000)] public string MetadataJson { get; set; } = "{}";
}

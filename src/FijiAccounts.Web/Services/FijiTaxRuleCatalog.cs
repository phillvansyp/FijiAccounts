using System.Text.Json;
using FijiAccounts.Web.Data;

namespace FijiAccounts.Web.Services;

public sealed record FijiTaxRuleDescriptor(
    FijiTaxType TaxType,
    string Version,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveTo,
    decimal? Rate,
    IReadOnlyList<string> Sources,
    object Parameters)
{
    public string ParametersJson => JsonSerializer.Serialize(Parameters);
    public string SourceUrlsJson => JsonSerializer.Serialize(Sources);
}

public static class FijiTaxRuleCatalog
{
    private const string FrcsRates = "https://frcs.org.fj/tax-rates-and-codes/";

    private static readonly IReadOnlyDictionary<FijiTaxType, FijiTaxRuleDescriptor> Rules =
        new Dictionary<FijiTaxType, FijiTaxRuleDescriptor>
        {
            [FijiTaxType.CorporateIncomeTax] = new(
                FijiTaxType.CorporateIncomeTax,
                "FJ-CIT-2024-25.0",
                new DateOnly(2024, 1, 1),
                null,
                0.25m,
                [FrcsRates],
                new { StandardRate = 0.25m, ListedCompanyConcessionRequiresManualReview = true }),
            [FijiTaxType.FringeBenefitsTax] = new(
                FijiTaxType.FringeBenefitsTax,
                "FJ-FBT-2026-20.0",
                new DateOnly(2026, 1, 1),
                null,
                0.20m,
                [FrcsRates, "https://frcs.org.fj/our-services/taxation-section/non-individuals/reporting-and-paying-taxes/fringe-benefit-tax/"],
                new { Rate = 0.20m, GrossUp = "A/(1-r)", Frequency = "Quarterly" }),
            [FijiTaxType.ProvisionalTax] = new(
                FijiTaxType.ProvisionalTax,
                "FJ-PT-2026-5.0",
                new DateOnly(2026, 1, 1),
                null,
                0.05m,
                [FrcsRates, "https://frcs.org.fj/our-services/taxation-section/non-individuals/reporting-and-paying-taxes/provisional-tax/"],
                new { Rate = 0.05m, AnnualCounterpartyThreshold = 1000m, Base = "VAT exclusive contract service payments" }),
            [FijiTaxType.VatForm5InputSchedule] = new(
                FijiTaxType.VatForm5InputSchedule,
                "FJ-VAT-FORM5-2025-08",
                new DateOnly(2025, 8, 1),
                null,
                null,
                ["https://frcs.org.fj/public-notice/vat-returns/", FrcsRates],
                new { StandardRate = 0.125m, RequiresSupplierTin = true, Schedule = "Form 5 input tax" }),
            [FijiTaxType.PayeFnpfFnuHandover] = new(
                FijiTaxType.PayeFnpfFnuHandover,
                "FJ-PAYROLL-HANDOVER-2026",
                new DateOnly(2026, 1, 1),
                null,
                null,
                ["https://frcs.org.fj/our-services/taxation-section/non-individuals/employers/", "https://www.fnu.ac.fj/about-fnu/professional-services/finance/departments/levy-and-grants/"],
                new { PayeSource = "Payroll Island imported calculation", FnuRate = 0.01m, FnuFrequency = "Six-monthly", FnpfSource = "Payroll Island imported calculation" }),
            [FijiTaxType.WithholdingTax] = new(
                FijiTaxType.WithholdingTax,
                "FJ-NRWT-2026",
                new DateOnly(2026, 1, 1),
                null,
                null,
                [FrcsRates],
                new { ProfessionalRoyaltyManagementRate = 0.15m, InterestRate = 0.10m, InsurancePremiumRate = 0.03m, TreatyOverrideRequiresReview = true }),
            [FijiTaxType.ResidentInterestWithholdingTax] = new(
                FijiTaxType.ResidentInterestWithholdingTax,
                "FJ-RIWT-2026-10.0",
                new DateOnly(2026, 1, 1),
                null,
                0.10m,
                [FrcsRates],
                new { Rate = 0.10m, Frequency = "Monthly" }),
            [FijiTaxType.CapitalGainsTax] = new(
                FijiTaxType.CapitalGainsTax,
                "FJ-CGT-2026-10.0",
                new DateOnly(2026, 1, 1),
                null,
                0.10m,
                [FrcsRates, "https://frcs.org.fj/our-services/taxation-section/individuals/tax-request/capital-gains-tax/"],
                new { Rate = 0.10m, Base = "VAT exclusive gain", FilingWindowDays = 30, ExemptionsRequireManualReview = true }),
            [FijiTaxType.ConditionalLevy] = new(
                FijiTaxType.ConditionalLevy,
                "FJ-CONDITIONAL-LEVIES-2026",
                new DateOnly(2026, 1, 1),
                null,
                null,
                [FrcsRates],
                new { RatesMustBeEnteredPerLine = true, ApplicabilityMustBeConfirmedByPractitioner = true, Examples = new[] { "Telecommunications levy", "Gambling turnover tax", "sector-specific levy" } }),
            [FijiTaxType.TourismServiceTax] = new(
                FijiTaxType.TourismServiceTax,
                "FJ-TST-2026-5.0",
                new DateOnly(2026, 9, 1),
                new DateOnly(2027, 8, 31),
                0.05m,
                ["https://frcs.org.fj/files/2026/08/SIG-on-Tourism-ServiceS-Tax-version-2-final-27Aug2026.pdf"],
                new
                {
                    Rate = 0.05m,
                    RegistrationThreshold = 2_000_000m,
                    Basis = "Amounts collected for prescribed tourism services",
                    Frequency = "Monthly",
                    NilReturnRequired = true,
                    Due = "Last day of following month",
                    RetentionYears = 7
                })
        };

    public static FijiTaxRuleDescriptor Get(FijiTaxType type, DateOnly onDate)
    {
        var rule = Rules[type];
        if (onDate < rule.EffectiveFrom || rule.EffectiveTo is DateOnly to && onDate > to)
        {
            throw new InvalidOperationException(
                $"No Fiji {type} rule pack is available for {onDate:dd MMM yyyy}.");
        }
        return rule;
    }

    public static IReadOnlyList<FijiTaxRuleDescriptor> Current => Rules.Values.ToList();
}

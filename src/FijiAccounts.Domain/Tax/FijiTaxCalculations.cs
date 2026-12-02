namespace FijiAccounts.Domain.Tax;

public sealed record FijiTaxCalculation(
    decimal GrossAmount,
    decimal TaxableAmount,
    decimal TaxAmount,
    decimal CreditsAmount = 0m)
{
    public decimal NetAmount => TaxAmount - CreditsAmount;
}

public static class FijiTaxCalculations
{
    public static FijiTaxCalculation CorporateIncomeTax(
        decimal accountingProfit,
        decimal taxAdjustments,
        decimal taxCredits,
        decimal rate = 0.25m)
    {
        ValidateRate(rate);
        ValidateNonNegative(taxCredits, nameof(taxCredits));
        var taxable = Math.Max(0m, accountingProfit + taxAdjustments);
        return new FijiTaxCalculation(
            Round(accountingProfit),
            Round(taxable),
            Round(taxable * rate),
            Round(taxCredits));
    }

    public static FijiTaxCalculation FringeBenefitsTax(
        decimal benefitValue,
        decimal rate = 0.20m)
    {
        ValidateNonNegative(benefitValue, nameof(benefitValue));
        ValidateRate(rate);
        if (rate == 1m)
        {
            throw new ArgumentOutOfRangeException(nameof(rate), "The FBT rate must be below 100%.");
        }

        var taxable = benefitValue / (1m - rate);
        return new FijiTaxCalculation(
            Round(benefitValue),
            Round(taxable),
            Round(taxable * rate));
    }

    public static FijiTaxCalculation ProvisionalTax(
        decimal vatExclusiveContractPayments,
        decimal rate = 0.05m)
    {
        ValidateNonNegative(vatExclusiveContractPayments, nameof(vatExclusiveContractPayments));
        ValidateRate(rate);
        return FlatTax(vatExclusiveContractPayments, rate);
    }

    public static FijiTaxCalculation WithholdingTax(
        decimal taxablePayment,
        decimal rate)
    {
        ValidateNonNegative(taxablePayment, nameof(taxablePayment));
        ValidateRate(rate);
        return FlatTax(taxablePayment, rate);
    }

    public static FijiTaxCalculation CapitalGainsTax(
        decimal vatExclusiveProceeds,
        decimal costBase,
        decimal disposalCosts,
        bool isExempt,
        decimal rate = 0.10m)
    {
        ValidateNonNegative(vatExclusiveProceeds, nameof(vatExclusiveProceeds));
        ValidateNonNegative(costBase, nameof(costBase));
        ValidateNonNegative(disposalCosts, nameof(disposalCosts));
        ValidateRate(rate);
        var gain = Math.Max(0m, vatExclusiveProceeds - costBase - disposalCosts);
        return new FijiTaxCalculation(
            Round(vatExclusiveProceeds),
            Round(isExempt ? 0m : gain),
            Round(isExempt ? 0m : gain * rate));
    }

    public static FijiTaxCalculation Levy(decimal levyBase, decimal rate)
    {
        ValidateNonNegative(levyBase, nameof(levyBase));
        ValidateRate(rate);
        return FlatTax(levyBase, rate);
    }

    private static FijiTaxCalculation FlatTax(decimal value, decimal rate) =>
        new(Round(value), Round(value), Round(value * rate));

    private static decimal Round(decimal value) =>
        decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    private static void ValidateRate(decimal rate)
    {
        if (rate < 0m || rate > 1m)
        {
            throw new ArgumentOutOfRangeException(nameof(rate), "A tax rate must be between 0% and 100%.");
        }
    }

    private static void ValidateNonNegative(decimal value, string parameter)
    {
        if (value < 0m)
        {
            throw new ArgumentOutOfRangeException(parameter, "The amount cannot be negative.");
        }
    }
}

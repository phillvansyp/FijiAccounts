using FijiAccounts.Domain.Accounting;
using FijiAccounts.Domain.Tax;

namespace FijiAccounts.Domain.Tests;

public sealed class FijiTourismServiceTaxTests
{
    [Fact]
    public void CalculatesVatAndTstSeparatelyFromServiceCharge()
    {
        var result = FijiTourismServiceTax.Calculate(
            new Money(100m, "FJD"),
            new DateOnly(2026, 9, 1),
            new DateOnly(2026, 9, 1));

        Assert.Equal(100m, result.Charge.Amount);
        Assert.Equal(12.50m, result.Vat.Amount);
        Assert.Equal(5m, result.TourismServiceTax.Amount);
        Assert.Equal(117.50m, result.Total.Amount);
    }

    [Theory]
    [InlineData(2026, 8, 31)]
    [InlineData(2027, 9, 1)]
    public void RejectsBookingOutsideTemporaryEffectiveWindow(int year, int month, int day)
    {
        Assert.Throws<DomainException>(() => FijiTourismServiceTax.Calculate(
            new Money(100m, "FJD"),
            new DateOnly(year, month, day),
            new DateOnly(2026, 9, 1)));
    }

    [Fact]
    public void ThresholdMustBeExceededNotMerelyMet()
    {
        Assert.False(FijiTourismServiceTax.IsAboveRegistrationThreshold(2_000_000m));
        Assert.True(FijiTourismServiceTax.IsAboveRegistrationThreshold(2_000_000.01m));
    }
}

using System.Net;
using System.Text.Json;
using FijiAccounts.Domain.Fiscalisation;
using FijiAccounts.Web.Services;

namespace FijiAccounts.Web.Tests;

public sealed class FrcsVsdcWireProtocolTests
{
    [Fact]
    public void SerialisesTheOfficialV3InvoiceShape()
    {
        var submission = Submission();

        using var json = JsonDocument.Parse(
            FrcsVsdcWireProtocol.SerializeSubmission(submission));
        var root = json.RootElement;

        Assert.Equal("Normal", root.GetProperty("invoiceType").GetString());
        Assert.Equal("Sale", root.GetProperty("transactionType").GetString());
        Assert.Equal("INV-100", root.GetProperty("invoiceNumber").GetString());
        Assert.Equal("Card", root.GetProperty("payment")[0]
            .GetProperty("paymentType").GetString());
        Assert.Equal("G", root.GetProperty("items")[0]
            .GetProperty("labels")[0].GetString());
        Assert.Equal("0", root.GetProperty("options")
            .GetProperty("omitQRCodeGen").GetString());
    }

    [Fact]
    public void UsesTheDurableRecordIdAsTheRequestId()
    {
        var id = Guid.Parse("bcaee5b8-1420-4950-b784-e83b98532ba5");

        Assert.Equal("bcaee5b814204950b784e83b98532ba5",
            FrcsVsdcWireProtocol.CreateRequestId(id));
    }

    [Fact]
    public void EndpointMustBeHttpsAndExplicitlyAllowed()
    {
        var endpoint = FrcsVsdcWireProtocol.BuildEndpoint(
            "https://vsdc.sandbox.vms.frcs.org.fj/",
            "/api/v3/invoices",
            ["vsdc.sandbox.vms.frcs.org.fj"]);

        Assert.Equal(
            "https://vsdc.sandbox.vms.frcs.org.fj/api/v3/invoices",
            endpoint.AbsoluteUri);
        Assert.Throws<InvalidOperationException>(() =>
            FrcsVsdcWireProtocol.BuildEndpoint(
                "https://example.com/",
                "/api/v3/invoices",
                ["vsdc.sandbox.vms.frcs.org.fj"]));
    }

    [Fact]
    public void ParsesAndPreservesAnAcceptedResponse()
    {
        const string body = """
            {
              "invoiceNumber": "ABC1-ABC1-123",
              "sdcDateTime": "2026-12-04T13:20:30+12:00",
              "verificationUrl": "https://verify.example/123",
              "verificationQRCode": "base64-value"
            }
            """;

        var result = FrcsVsdcWireProtocol.ParseAcceptedResponse(body);

        Assert.Equal(FiscalisationOutcome.Accepted, result.Outcome);
        Assert.Equal("ABC1-ABC1-123", result.SdcInvoiceNumber);
        Assert.Equal("https://verify.example/123", result.VerificationUrl);
        Assert.Equal(body, result.SignedPayload);
    }

    [Fact]
    public void MissingFiscalNumberRemainsAnUnknownOutcome()
    {
        var result = FrcsVsdcWireProtocol.ParseAcceptedResponse(
            "{\"sdcDateTime\":\"2026-12-04T13:20:30+12:00\"}");

        Assert.Equal(FiscalisationOutcome.Unknown, result.Outcome);
        Assert.Equal("FRCS_INCOMPLETE_RESPONSE", result.ErrorCode);
    }

    [Fact]
    public void ParsesStructuredRejectionWithoutPersistingProxyHtml()
    {
        var structured = FrcsVsdcWireProtocol.ParseRejectedResponse(
            "{\"errorCode\":\"1100\",\"message\":\"Invalid invoice\"}",
            HttpStatusCode.BadRequest);
        var proxy = FrcsVsdcWireProtocol.ParseRejectedResponse(
            "<html>secret proxy page</html>",
            HttpStatusCode.Forbidden);

        Assert.Equal("1100", structured.ErrorCode);
        Assert.Equal("Invalid invoice", structured.ErrorMessage);
        Assert.Equal("FRCS_HTTP_403", proxy.ErrorCode);
        Assert.DoesNotContain("proxy page", proxy.ErrorMessage);
    }

    private static FiscalInvoiceSubmission Submission() => new(
        Guid.Parse("0bd2ab7a-0c27-4533-bd1d-37b17f18a119"),
        "INV-100",
        new DateTimeOffset(2026, 12, 4, 13, 20, 30, TimeSpan.FromHours(12)),
        "FJD",
        FiscalInvoiceType.Normal,
        FiscalTransactionType.Sale,
        [new FiscalInvoiceItem("Service", 1m, 112.50m, 112.50m, ["G"])],
        [new FiscalPayment(112.50m, FiscalPaymentType.Card)],
        CashierId: "cashier@example.com",
        BuyerId: "123456789");
}


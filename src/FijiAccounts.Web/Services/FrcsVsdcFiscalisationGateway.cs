using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FijiAccounts.Domain.Fiscalisation;
using FijiAccounts.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FijiAccounts.Web.Services;

public sealed class FrcsVsdcFiscalisationGateway(
    ApplicationDbContext db,
    IOptions<FrcsVsdcOptions> configuredOptions,
    ILogger<FrcsVsdcFiscalisationGateway> logger) : IFiscalisationGateway
{
    private readonly FrcsVsdcOptions options = configuredOptions.Value;

    public Task<FiscalisationResult> FiscaliseAsync(
        FiscalInvoiceSubmission submission,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ContextRequired());

    public Task<FiscalisationResult> RecoverLastResultAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ContextRequired());

    public async Task<FiscalisationResult> FiscaliseAsync(
        Guid organisationId,
        Guid recordId,
        FiscalInvoiceSubmission submission,
        CancellationToken cancellationToken = default)
    {
        FiscalInvoiceSubmissionValidator.Validate(submission);

        FrcsVsdcContext context;
        try
        {
            context = await ResolveContextAsync(organisationId, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return ConfigurationRejected(ex.Message);
        }

        var requestId = FrcsVsdcWireProtocol.CreateRequestId(recordId);
        var endpoint = FrcsVsdcWireProtocol.BuildEndpoint(
            context.SubmissionEndpoint,
            "/api/v3/invoices",
            options.AllowedHosts);

        using var client = CreateClient(context);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(
                FrcsVsdcWireProtocol.SerializeSubmission(submission),
                Encoding.UTF8,
                "application/json")
        };
        AddCommonHeaders(request, requestId, includePac: true, context.Credential.Pac!);

        logger.LogInformation(
            "Submitting FRCS V-SDC fiscal record {RecordId} for organisation {OrganisationId} to {Host}.",
            recordId,
            organisationId,
            endpoint.Host);

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return FrcsVsdcWireProtocol.ParseAcceptedResponse(body);
        }

        if (response.StatusCode is HttpStatusCode.RequestTimeout or
            HttpStatusCode.TooManyRequests ||
            (int)response.StatusCode >= 500)
        {
            throw new HttpRequestException(
                "The FRCS V-SDC response was uncertain and must be recovered before retrying.",
                null,
                response.StatusCode);
        }

        return FrcsVsdcWireProtocol.ParseRejectedResponse(body, response.StatusCode);
    }

    public async Task<FiscalisationResult> RecoverLastResultAsync(
        Guid organisationId,
        Guid recordId,
        CancellationToken cancellationToken = default)
    {
        FrcsVsdcContext context;
        try
        {
            context = await ResolveContextAsync(organisationId, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return ConfigurationRejected(ex.Message);
        }

        var requestId = FrcsVsdcWireProtocol.CreateRequestId(recordId);
        var endpoint = FrcsVsdcWireProtocol.BuildEndpoint(
            context.SubmissionEndpoint,
            $"/api/v3/invoices/{requestId}",
            options.AllowedHosts);

        using var client = CreateClient(context);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        AddCommonHeaders(request, requestId, includePac: false, pac: null);

        logger.LogInformation(
            "Recovering FRCS V-SDC result for fiscal record {RecordId} and organisation {OrganisationId} from {Host}.",
            recordId,
            organisationId,
            endpoint.Host);

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound ||
            string.Equals(body.Trim(), "null", StringComparison.OrdinalIgnoreCase))
        {
            return new FiscalisationResult(
                FiscalisationOutcome.Unknown,
                ErrorCode: "FRCS_RESULT_NOT_FOUND",
                ErrorMessage: "FRCS has no saved result for this request identifier yet.");
        }

        if (response.IsSuccessStatusCode)
        {
            return FrcsVsdcWireProtocol.ParseAcceptedResponse(body);
        }

        if (response.StatusCode is HttpStatusCode.RequestTimeout or
            HttpStatusCode.TooManyRequests ||
            (int)response.StatusCode >= 500)
        {
            throw new HttpRequestException(
                "The FRCS V-SDC recovery response was not received.",
                null,
                response.StatusCode);
        }

        return FrcsVsdcWireProtocol.ParseRejectedResponse(body, response.StatusCode);
    }

    private async Task<FrcsVsdcContext> ResolveContextAsync(
        Guid organisationId,
        CancellationToken cancellationToken)
    {
        if (!options.Enabled)
        {
            throw new InvalidOperationException(
                "The FRCS V-SDC adapter is disabled in application configuration.");
        }

        var configuration = await db.FiscalisationConfigurations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OrganisationId == organisationId, cancellationToken)
            ?? throw new InvalidOperationException(
                "Fiscalisation settings have not been configured for this organisation.");

        if (!configuration.IsEnabled)
        {
            throw new InvalidOperationException(
                "Fiscalisation is disabled for this organisation.");
        }
        if (string.IsNullOrWhiteSpace(configuration.SubmissionEndpoint))
        {
            throw new InvalidOperationException("The FRCS V-SDC endpoint is missing.");
        }
        if (string.IsNullOrWhiteSpace(configuration.CredentialReference))
        {
            throw new InvalidOperationException("The FRCS credential reference is missing.");
        }
        if (configuration.Environment == FiscalisationEnvironment.Production)
        {
            if (!configuration.LiveSubmissionEnabled)
            {
                throw new InvalidOperationException(
                    "Production FRCS submission is disabled for this organisation.");
            }
            if (configuration.EffectiveFrom is null ||
                configuration.EffectiveFrom > DateOnly.FromDateTime(DateTime.UtcNow))
            {
                throw new InvalidOperationException(
                    "The production fiscalisation effective date has not been reached.");
            }
        }

        var credential = options.Credentials.FirstOrDefault(pair =>
            pair.Key.Equals(
                configuration.CredentialReference,
                StringComparison.OrdinalIgnoreCase)).Value
            ?? throw new InvalidOperationException(
                "The referenced FRCS credential is not available in secret configuration.");
        if (string.IsNullOrWhiteSpace(credential.Pac))
        {
            throw new InvalidOperationException("The referenced FRCS PAC is missing.");
        }
        if (string.IsNullOrWhiteSpace(credential.CertificatePath) &&
            string.IsNullOrWhiteSpace(configuration.CertificateThumbprint))
        {
            throw new InvalidOperationException(
                "Configure either a PFX certificate path or a certificate-store thumbprint.");
        }

        FrcsVsdcWireProtocol.BuildEndpoint(
            configuration.SubmissionEndpoint,
            "/api/v3/invoices",
            options.AllowedHosts);

        return new FrcsVsdcContext(
            configuration.SubmissionEndpoint,
            configuration.CertificateThumbprint,
            credential);
    }

    private HttpClient CreateClient(FrcsVsdcContext context)
    {
        var certificate = LoadCertificate(context);
        var handler = new HttpClientHandler
        {
            ClientCertificateOptions = ClientCertificateOption.Manual
        };
        handler.ClientCertificates.Add(certificate);

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(options.RequestTimeoutSeconds, 5, 120))
        };
    }

    private static X509Certificate2 LoadCertificate(FrcsVsdcContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.Credential.CertificatePath))
        {
            var path = Path.GetFullPath(context.Credential.CertificatePath);
            if (!File.Exists(path))
            {
                throw new InvalidOperationException(
                    "The configured FRCS client certificate file was not found.");
            }

            try
            {
                var certificate = X509CertificateLoader.LoadPkcs12FromFile(
                    path,
                    context.Credential.CertificatePassword,
                    X509KeyStorageFlags.EphemeralKeySet);
                if (!certificate.HasPrivateKey)
                {
                    certificate.Dispose();
                    throw new InvalidOperationException(
                        "The configured FRCS certificate does not contain a private key.");
                }
                return certificate;
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex) when (ex is CryptographicException or IOException)
            {
                throw new InvalidOperationException(
                    "The configured FRCS client certificate could not be loaded.", ex);
            }
        }

        var thumbprint = context.CertificateThumbprint!
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            using var store = new X509Store(StoreName.My, location);
            store.Open(OpenFlags.ReadOnly);
            var certificate = store.Certificates
                .Find(X509FindType.FindByThumbprint, thumbprint, validOnly: true)
                .OfType<X509Certificate2>()
                .FirstOrDefault(x => x.HasPrivateKey);
            if (certificate is not null)
            {
                return certificate;
            }
        }

        throw new InvalidOperationException(
            "The configured FRCS client certificate was not found in the certificate store.");
    }

    private void AddCommonHeaders(
        HttpRequestMessage request,
        string requestId,
        bool includePac,
        string? pac)
    {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation(
            "Accept-Language",
            string.IsNullOrWhiteSpace(options.AcceptLanguage) ? "en-US" : options.AcceptLanguage);
        request.Headers.TryAddWithoutValidation("RequestId", requestId);
        if (includePac)
        {
            request.Headers.TryAddWithoutValidation("PAC", pac);
        }
    }

    private static FiscalisationResult ContextRequired() => new(
        FiscalisationOutcome.Rejected,
        ErrorCode: "FRCS_CONTEXT_REQUIRED",
        ErrorMessage: "FRCS submission requires an organisation and durable fiscal record identifier.");

    private static FiscalisationResult ConfigurationRejected(string message) => new(
        FiscalisationOutcome.Rejected,
        ErrorCode: "FRCS_CONFIGURATION_INVALID",
        ErrorMessage: message);

    private sealed record FrcsVsdcContext(
        string SubmissionEndpoint,
        string? CertificateThumbprint,
        FrcsVsdcCredentialOptions Credential);
}

public static class FrcsVsdcWireProtocol
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string CreateRequestId(Guid recordId) => recordId.ToString("N");

    public static Uri BuildEndpoint(
        string configuredEndpoint,
        string path,
        IReadOnlyCollection<string> allowedHosts)
    {
        if (!Uri.TryCreate(configuredEndpoint.Trim(), UriKind.Absolute, out var configured) ||
            configured.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(configured.UserInfo) ||
            !string.IsNullOrEmpty(configured.Query) ||
            !string.IsNullOrEmpty(configured.Fragment) ||
            !configured.IsDefaultPort && configured.Port != 443)
        {
            throw new InvalidOperationException(
                "The FRCS endpoint must be an HTTPS URL on the default TLS port without credentials, query text or a fragment.");
        }

        if (allowedHosts.Count == 0 ||
            !allowedHosts.Any(host => configured.Host.Equals(host, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "The FRCS endpoint host is not in the configured allow-list.");
        }

        return new UriBuilder(configured)
        {
            Path = path,
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;
    }

    public static string SerializeSubmission(FiscalInvoiceSubmission submission)
    {
        FiscalInvoiceSubmissionValidator.Validate(submission);
        var model = new
        {
            dateAndTimeOfIssue = submission.IssuedAt.ToString("O", CultureInfo.InvariantCulture),
            cashier = string.IsNullOrWhiteSpace(submission.CashierId)
                ? "Account Island"
                : submission.CashierId.Trim(),
            buyerId = NullIfWhiteSpace(submission.BuyerId),
            buyerCostCenterId = NullIfWhiteSpace(submission.BuyerCostCentreId),
            invoiceType = submission.InvoiceType,
            transactionType = submission.TransactionType,
            payment = submission.Payments.Select(payment => new
            {
                amount = payment.Amount,
                paymentType = payment.Type
            }),
            invoiceNumber = submission.SourceDocumentNumber,
            referentDocumentNumber = NullIfWhiteSpace(submission.ReferentDocumentNumber),
            referentDocumentDT = submission.ReferentDocumentIssuedAt?.ToString(
                "O", CultureInfo.InvariantCulture),
            options = new
            {
                omitQRCodeGen = "0",
                omitTextualRepresentation = "0"
            },
            items = submission.Items.Select(item => new
            {
                name = item.Name,
                quantity = item.Quantity,
                unitPrice = item.UnitPrice,
                totalAmount = item.TotalAmount,
                labels = item.TaxLabels,
                gtin = NullIfWhiteSpace(item.Gtin)
            })
        };

        return JsonSerializer.Serialize(model, SerializerOptions);
    }

    public static FiscalisationResult ParseAcceptedResponse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Unknown("FRCS_EMPTY_RESPONSE", "FRCS returned an empty response.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Unknown("FRCS_INVALID_RESPONSE", "FRCS returned an unexpected response.");
            }

            var root = document.RootElement;
            var invoiceNumber = FirstString(root, "invoiceNumber", "sdcInvoiceNumber");
            var issuedText = FirstString(root, "sdcDateTime", "dateAndTimeOfIssue");
            if (string.IsNullOrWhiteSpace(invoiceNumber) ||
                !DateTimeOffset.TryParse(
                    issuedText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var issuedAt))
            {
                return Unknown(
                    "FRCS_INCOMPLETE_RESPONSE",
                    "FRCS did not return both a fiscal invoice number and SDC issue time.");
            }

            return new FiscalisationResult(
                FiscalisationOutcome.Accepted,
                invoiceNumber,
                issuedAt,
                FirstString(root, "verificationUrl"),
                FirstString(root, "verificationQRCode", "verificationQrCode", "qrCode"),
                body);
        }
        catch (JsonException)
        {
            return Unknown("FRCS_INVALID_JSON", "FRCS returned invalid JSON.");
        }
    }

    public static FiscalisationResult ParseRejectedResponse(
        string body,
        HttpStatusCode statusCode)
    {
        string? code = null;
        string? message = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    code = FirstString(document.RootElement, "errorCode", "code");
                    message = FirstString(
                        document.RootElement,
                        "errorMessage",
                        "message",
                        "messages",
                        "error");
                }
            }
            catch (JsonException)
            {
                // Do not persist arbitrary HTML or proxy error bodies.
            }
        }

        return new FiscalisationResult(
            FiscalisationOutcome.Rejected,
            ErrorCode: code ?? $"FRCS_HTTP_{(int)statusCode}",
            ErrorMessage: message ?? $"FRCS rejected the request with HTTP {(int)statusCode}.");
    }

    private static FiscalisationResult Unknown(string code, string message) => new(
        FiscalisationOutcome.Unknown,
        ErrorCode: code,
        ErrorMessage: message);

    private static string? FirstString(JsonElement element, params string[] names)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (names.Any(name => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) &&
                property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }
        return null;
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}


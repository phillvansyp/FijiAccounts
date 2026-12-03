using System.Text.Json;
using FijiAccounts.Domain.Fiscalisation;
using FijiAccounts.Domain.Tax;
using FijiAccounts.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FijiAccounts.Web.Services;

public sealed record UpdateFiscalisationConfigurationRequest(
    Guid OrganisationId,
    bool IsEnabled,
    FiscalPaymentType DefaultPaymentType,
    string? StandardTaxLabel,
    string? ZeroRatedTaxLabel,
    string? ExemptTaxLabel,
    string? OutOfScopeTaxLabel,
    string? AccreditedProviderName = null,
    string? SubmissionEndpoint = null,
    FiscalisationEnvironment Environment = FiscalisationEnvironment.Sandbox,
    string? FrcsTaxAccountNumber = null,
    string? MerchantIdentifier = null,
    string? SdcIdentifier = null,
    string? TerminalIdentifier = null,
    string? AccreditationReference = null,
    string? CredentialReference = null,
    string? CertificateThumbprint = null,
    DateOnly? EffectiveFrom = null,
    bool LiveSubmissionEnabled = false,
    bool TourismServiceTaxRegistered = false,
    string? TourismServiceTaxRegistrationNumber = null);

public sealed class FiscalisationConfigurationService(
    ApplicationDbContext db,
    TenantAccessService access,
    IWebHostEnvironment environment)
{
    public async Task<FiscalisationConfiguration?> GetAsync(
        string userId,
        Guid organisationId,
        CancellationToken cancellationToken = default)
    {
        if (await access.FindAsync(userId, organisationId) is null)
        {
            throw new UnauthorizedAccessException(
                "You cannot view fiscalisation settings for this organisation.");
        }

        return await db.FiscalisationConfigurations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OrganisationId == organisationId, cancellationToken);
    }

    public async Task<FiscalisationConfiguration> UpdateAsync(
        string userId,
        UpdateFiscalisationConfigurationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!await access.CanManageTeamAsync(userId, request.OrganisationId))
        {
            throw new UnauthorizedAccessException(
                "You cannot change fiscalisation settings for this organisation.");
        }

        var countryCode = await db.Organisations.AsNoTracking()
            .Where(x => x.Id == request.OrganisationId)
            .Select(x => x.CountryCode)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException("Organisation not found.");
        if (!countryCode.Equals("FJ", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "FRCS fiscalisation can only be configured for a Fiji organisation.");
        }
        if (!Enum.IsDefined(request.DefaultPaymentType))
        {
            throw new InvalidOperationException("Select a valid default payment type.");
        }
        if (!Enum.IsDefined(request.Environment))
        {
            throw new InvalidOperationException("Select a valid SDC environment.");
        }

        var providerName = Optional(request.AccreditedProviderName, 160, "accredited SDC provider");
        var endpoint = Optional(request.SubmissionEndpoint, 500, "submission endpoint");
        var taxAccount = Optional(request.FrcsTaxAccountNumber, 80, "FRCS tax account number");
        var merchant = Optional(request.MerchantIdentifier, 120, "merchant identifier");
        var sdc = Optional(request.SdcIdentifier, 120, "SDC identifier");
        var terminal = Optional(request.TerminalIdentifier, 120, "terminal identifier");
        var accreditation = Optional(request.AccreditationReference, 160, "accreditation reference");
        var credential = Optional(request.CredentialReference, 200, "credential reference");
        var thumbprint = Optional(request.CertificateThumbprint, 160, "certificate thumbprint");
        var tstRegistration = Optional(request.TourismServiceTaxRegistrationNumber, 80, "TST registration number");
        if (request.LiveSubmissionEnabled)
        {
            if (request.Environment != FiscalisationEnvironment.Production)
                throw new InvalidOperationException("Live submission requires the Production SDC environment.");
            if (new[] { providerName, endpoint, taxAccount, merchant, sdc, terminal, accreditation, credential, thumbprint }
                .Any(string.IsNullOrWhiteSpace) || request.EffectiveFrom is null)
                throw new InvalidOperationException("Complete the accredited SDC, FRCS account, credential reference, certificate and effective-date fields before enabling live submission.");
            throw new InvalidOperationException("Live submission is not enabled until an accredited SDC adapter and verified FRCS connection are installed.");
        }

        var labels = new
        {
            Standard = Label(request.StandardTaxLabel) ?? "G",
            ZeroRated = Label(request.ZeroRatedTaxLabel),
            Exempt = Label(request.ExemptTaxLabel),
            OutOfScope = Label(request.OutOfScopeTaxLabel)
        };
        if (!string.Equals(labels.Standard, "G", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Fiji standard-rated VAT must use FRCS tax label G (12.5%).");
        }
        if (request.IsEnabled && !environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "Fiscalisation cannot be enabled until an accredited SDC adapter is configured.");
        }
        if (request.IsEnabled && new[]
            {
                labels.Standard, labels.ZeroRated, labels.Exempt, labels.OutOfScope
            }.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException(
                "Enter a verified SDC label for every VAT treatment before enabling fiscalisation.");
        }

        var configuration = await db.FiscalisationConfigurations.SingleOrDefaultAsync(
            x => x.OrganisationId == request.OrganisationId,
            cancellationToken);
        var previous = configuration is null ? null : new
        {
            configuration.IsEnabled,
            Payment = configuration.DefaultPaymentType.ToString(),
            configuration.StandardTaxLabel,
            configuration.ZeroRatedTaxLabel,
            configuration.ExemptTaxLabel,
            configuration.OutOfScopeTaxLabel
            ,
            configuration.TourismServiceTaxRegistered,
            configuration.TourismServiceTaxLabel,
            configuration.TourismServiceTaxRegistrationNumber
        };
        configuration ??= new FiscalisationConfiguration
        {
            OrganisationId = request.OrganisationId
        };
        if (db.Entry(configuration).State == EntityState.Detached)
        {
            db.FiscalisationConfigurations.Add(configuration);
        }

        configuration.IsEnabled = request.IsEnabled;
        configuration.DefaultPaymentType = request.DefaultPaymentType;
        configuration.StandardTaxLabel = labels.Standard;
        configuration.ZeroRatedTaxLabel = labels.ZeroRated;
        configuration.ExemptTaxLabel = labels.Exempt;
        configuration.OutOfScopeTaxLabel = labels.OutOfScope;
        configuration.TourismServiceTaxRegistered = request.TourismServiceTaxRegistered;
        configuration.TourismServiceTaxLabel = "H";
        configuration.TourismServiceTaxRegistrationNumber = tstRegistration;
        configuration.TourismServiceTaxConfirmedAt = request.TourismServiceTaxRegistered
            ? configuration.TourismServiceTaxConfirmedAt ?? DateTimeOffset.UtcNow
            : null;
        configuration.AccreditedProviderName = providerName;
        configuration.SubmissionEndpoint = endpoint;
        configuration.Environment = request.Environment;
        configuration.FrcsTaxAccountNumber = taxAccount;
        configuration.MerchantIdentifier = merchant;
        configuration.SdcIdentifier = sdc;
        configuration.TerminalIdentifier = terminal;
        configuration.AccreditationReference = accreditation;
        configuration.CredentialReference = credential;
        configuration.CertificateThumbprint = thumbprint;
        configuration.EffectiveFrom = request.EffectiveFrom;
        configuration.LiveSubmissionEnabled = false;
        configuration.UpdatedAt = DateTimeOffset.UtcNow;
        configuration.UpdatedByUserId = userId;

        db.AuditEvents.Add(new AuditEvent
        {
            OrganisationId = request.OrganisationId,
            EventType = "FiscalisationConfigurationUpdated",
            EntityType = nameof(FiscalisationConfiguration),
            EntityId = request.OrganisationId.ToString(),
            UserId = userId,
            JsonData = JsonSerializer.Serialize(new
            {
                Old = previous,
                New = new
                {
                    configuration.IsEnabled,
                    Payment = configuration.DefaultPaymentType.ToString(),
                    configuration.StandardTaxLabel,
                    configuration.ZeroRatedTaxLabel,
                    configuration.ExemptTaxLabel,
                    configuration.OutOfScopeTaxLabel,
                    configuration.TourismServiceTaxRegistered,
                    configuration.TourismServiceTaxLabel,
                    configuration.TourismServiceTaxRegistrationNumber,
                    Simulator = environment.IsDevelopment()
                }
            })
        });
        if (configuration.TourismServiceTaxRegistered &&
            !await db.LedgerAccounts.AnyAsync(
                x => x.OrganisationId == request.OrganisationId && x.Code == "2110",
                cancellationToken))
        {
            db.LedgerAccounts.Add(new LedgerAccount
            {
                OrganisationId = request.OrganisationId,
                Code = "2110",
                Name = "Tourism Service Tax Payable",
                Type = FijiAccounts.Domain.Accounting.AccountType.Liability,
                IsSystemAccount = true,
                IsActive = true
            });
        }
        await db.SaveChangesAsync(cancellationToken);
        return configuration;
    }

    public static IReadOnlyDictionary<VatTreatment, IReadOnlyCollection<string>>
        TaxLabels(FiscalisationConfiguration configuration) =>
        new Dictionary<VatTreatment, IReadOnlyCollection<string>>
        {
            [VatTreatment.Standard] = Values(configuration.StandardTaxLabel),
            [VatTreatment.ZeroRated] = Values(configuration.ZeroRatedTaxLabel),
            [VatTreatment.Exempt] = Values(configuration.ExemptTaxLabel),
            [VatTreatment.OutOfScope] = Values(configuration.OutOfScopeTaxLabel)
        };

    private static string? Label(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var result = value.Trim();
        if (result.Length > 80)
        {
            throw new InvalidOperationException("SDC tax labels cannot exceed 80 characters.");
        }
        return result;
    }

    private static string? Optional(string? value, int max, string label)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var result = value.Trim();
        if (result.Length > max) throw new InvalidOperationException($"The {label} cannot exceed {max} characters.");
        return result;
    }

    private static IReadOnlyCollection<string> Values(string? value) =>
        string.IsNullOrWhiteSpace(value) ? [] : [value];
}

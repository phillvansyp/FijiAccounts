using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FijiAccounts.Web.Data.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261202060000_AddAccreditedSdcConfiguration")]
public partial class AddAccreditedSdcConfiguration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("AccreditedProviderName", "FiscalisationConfigurations", maxLength: 160, nullable: true);
        migrationBuilder.AddColumn<string>("SubmissionEndpoint", "FiscalisationConfigurations", maxLength: 500, nullable: true);
        migrationBuilder.AddColumn<int>("Environment", "FiscalisationConfigurations", nullable: false, defaultValue: 0);
        migrationBuilder.AddColumn<string>("FrcsTaxAccountNumber", "FiscalisationConfigurations", maxLength: 80, nullable: true);
        migrationBuilder.AddColumn<string>("MerchantIdentifier", "FiscalisationConfigurations", maxLength: 120, nullable: true);
        migrationBuilder.AddColumn<string>("SdcIdentifier", "FiscalisationConfigurations", maxLength: 120, nullable: true);
        migrationBuilder.AddColumn<string>("TerminalIdentifier", "FiscalisationConfigurations", maxLength: 120, nullable: true);
        migrationBuilder.AddColumn<string>("AccreditationReference", "FiscalisationConfigurations", maxLength: 160, nullable: true);
        migrationBuilder.AddColumn<string>("CredentialReference", "FiscalisationConfigurations", maxLength: 200, nullable: true);
        migrationBuilder.AddColumn<string>("CertificateThumbprint", "FiscalisationConfigurations", maxLength: 160, nullable: true);
        migrationBuilder.AddColumn<DateOnly>("EffectiveFrom", "FiscalisationConfigurations", nullable: true);
        migrationBuilder.AddColumn<bool>("LiveSubmissionEnabled", "FiscalisationConfigurations", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<DateTimeOffset>("ConnectionVerifiedAt", "FiscalisationConfigurations", nullable: true);
        migrationBuilder.AddColumn<string>("ConnectionVerifiedByUserId", "FiscalisationConfigurations", maxLength: 450, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var column in new[]
        {
            "AccreditedProviderName", "SubmissionEndpoint", "Environment", "FrcsTaxAccountNumber",
            "MerchantIdentifier", "SdcIdentifier", "TerminalIdentifier", "AccreditationReference",
            "CredentialReference", "CertificateThumbprint", "EffectiveFrom", "LiveSubmissionEnabled",
            "ConnectionVerifiedAt", "ConnectionVerifiedByUserId"
        })
        {
            migrationBuilder.DropColumn(column, "FiscalisationConfigurations");
        }
    }
}

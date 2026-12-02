using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FijiAccounts.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFijiTaxWorkflow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FijiTaxRuleApprovals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OrganisationId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TaxType = table.Column<int>(type: "INTEGER", nullable: false),
                    RuleVersion = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    EffectiveFrom = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    EffectiveTo = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    ParametersJson = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                    SourceUrlsJson = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                    ReviewedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ReviewedByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    ReviewReference = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RevokedByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    RevocationReason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FijiTaxRuleApprovals", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FijiTaxRuleApprovals_Organisations_OrganisationId",
                        column: x => x.OrganisationId,
                        principalTable: "Organisations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FijiTaxFilings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OrganisationId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TaxType = table.Column<int>(type: "INTEGER", nullable: false),
                    PeriodStart = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    DueDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    RuleApprovalId = table.Column<Guid>(type: "TEXT", nullable: true),
                    RuleVersion = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    GrossAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    TaxableAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    TaxAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    CreditsAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    NetAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    CalculationJson = table.Column<string>(type: "TEXT", maxLength: 8000, nullable: false),
                    SourceSha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    PreparedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    PreparedByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    ReviewedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ReviewedByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    ReviewReference = table.Column<string>(type: "TEXT", maxLength: 120, nullable: true),
                    ReviewNotes = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    ReadyAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ReadyByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    FiledExternallyAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    FiledExternallyByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    ExternalFilingReference = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true),
                    PaidExternallyAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    PaidExternallyByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    ExternalPaymentReference = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FijiTaxFilings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FijiTaxFilings_FijiTaxRuleApprovals_RuleApprovalId",
                        column: x => x.RuleApprovalId,
                        principalTable: "FijiTaxRuleApprovals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FijiTaxFilings_Organisations_OrganisationId",
                        column: x => x.OrganisationId,
                        principalTable: "Organisations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FijiTaxScheduleLines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    FijiTaxFilingId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    TransactionDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    CounterpartyName = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true),
                    CounterpartyTin = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    Reference = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true),
                    Description = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    GrossAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    TaxableAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    Rate = table.Column<decimal>(type: "TEXT", precision: 9, scale: 6, nullable: false),
                    TaxAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    IsExempt = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsManual = table.Column<bool>(type: "INTEGER", nullable: false),
                    SourceType = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    SourceId = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    MetadataJson = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FijiTaxScheduleLines", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FijiTaxScheduleLines_FijiTaxFilings_FijiTaxFilingId",
                        column: x => x.FijiTaxFilingId,
                        principalTable: "FijiTaxFilings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FijiTaxFilings_OrganisationId_Status_DueDate",
                table: "FijiTaxFilings",
                columns: new[] { "OrganisationId", "Status", "DueDate" });

            migrationBuilder.CreateIndex(
                name: "IX_FijiTaxFilings_OrganisationId_TaxType_PeriodStart_PeriodEnd",
                table: "FijiTaxFilings",
                columns: new[] { "OrganisationId", "TaxType", "PeriodStart", "PeriodEnd" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FijiTaxFilings_RuleApprovalId",
                table: "FijiTaxFilings",
                column: "RuleApprovalId");

            migrationBuilder.CreateIndex(
                name: "IX_FijiTaxRuleApprovals_OrganisationId_TaxType_RuleVersion",
                table: "FijiTaxRuleApprovals",
                columns: new[] { "OrganisationId", "TaxType", "RuleVersion" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FijiTaxScheduleLines_FijiTaxFilingId_TransactionDate",
                table: "FijiTaxScheduleLines",
                columns: new[] { "FijiTaxFilingId", "TransactionDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FijiTaxScheduleLines");

            migrationBuilder.DropTable(
                name: "FijiTaxFilings");

            migrationBuilder.DropTable(
                name: "FijiTaxRuleApprovals");
        }
    }
}

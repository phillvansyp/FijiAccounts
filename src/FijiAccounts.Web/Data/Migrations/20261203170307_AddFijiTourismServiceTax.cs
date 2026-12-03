using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FijiAccounts.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFijiTourismServiceTax : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "TourismServiceTaxTotal",
                table: "SalesInvoices",
                type: "TEXT",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "TransactionTourismServiceTaxTotal",
                table: "SalesInvoices",
                type: "TEXT",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<DateOnly>(
                name: "TourismBookingDate",
                table: "SalesInvoiceLines",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "TourismServiceTaxAmount",
                table: "SalesInvoiceLines",
                type: "TEXT",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "TourismServiceTaxApplies",
                table: "SalesInvoiceLines",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "TourismServiceTaxRate",
                table: "SalesInvoiceLines",
                type: "TEXT",
                precision: 8,
                scale: 6,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "TransactionTourismServiceTaxAmount",
                table: "SalesInvoiceLines",
                type: "TEXT",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "TourismServiceTaxTotal",
                table: "SalesCreditNotes",
                type: "TEXT",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "TourismServiceTaxAmount",
                table: "SalesCreditNoteLines",
                type: "TEXT",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "TourismServiceTaxApplies",
                table: "SalesCreditNoteLines",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "TourismServiceTaxRate",
                table: "SalesCreditNoteLines",
                type: "TEXT",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TourismServiceTaxConfirmedAt",
                table: "FiscalisationConfigurations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TourismServiceTaxLabel",
                table: "FiscalisationConfigurations",
                type: "TEXT",
                maxLength: 80,
                nullable: false,
                defaultValue: "H");

            migrationBuilder.AddColumn<bool>(
                name: "TourismServiceTaxRegistered",
                table: "FiscalisationConfigurations",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TourismServiceTaxRegistrationNumber",
                table: "FiscalisationConfigurations",
                type: "TEXT",
                maxLength: 80,
                nullable: true);

            migrationBuilder.Sql(
                "UPDATE FiscalisationConfigurations SET StandardTaxLabel = 'G' WHERE StandardTaxLabel IS NULL OR TRIM(StandardTaxLabel) = '';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TourismServiceTaxTotal",
                table: "SalesInvoices");

            migrationBuilder.DropColumn(
                name: "TransactionTourismServiceTaxTotal",
                table: "SalesInvoices");

            migrationBuilder.DropColumn(
                name: "TourismBookingDate",
                table: "SalesInvoiceLines");

            migrationBuilder.DropColumn(
                name: "TourismServiceTaxAmount",
                table: "SalesInvoiceLines");

            migrationBuilder.DropColumn(
                name: "TourismServiceTaxApplies",
                table: "SalesInvoiceLines");

            migrationBuilder.DropColumn(
                name: "TourismServiceTaxRate",
                table: "SalesInvoiceLines");

            migrationBuilder.DropColumn(
                name: "TransactionTourismServiceTaxAmount",
                table: "SalesInvoiceLines");

            migrationBuilder.DropColumn(
                name: "TourismServiceTaxTotal",
                table: "SalesCreditNotes");

            migrationBuilder.DropColumn(
                name: "TourismServiceTaxAmount",
                table: "SalesCreditNoteLines");

            migrationBuilder.DropColumn(
                name: "TourismServiceTaxApplies",
                table: "SalesCreditNoteLines");

            migrationBuilder.DropColumn(
                name: "TourismServiceTaxRate",
                table: "SalesCreditNoteLines");

            migrationBuilder.DropColumn(
                name: "TourismServiceTaxConfirmedAt",
                table: "FiscalisationConfigurations");

            migrationBuilder.DropColumn(
                name: "TourismServiceTaxLabel",
                table: "FiscalisationConfigurations");

            migrationBuilder.DropColumn(
                name: "TourismServiceTaxRegistered",
                table: "FiscalisationConfigurations");

            migrationBuilder.DropColumn(
                name: "TourismServiceTaxRegistrationNumber",
                table: "FiscalisationConfigurations");
        }
    }
}

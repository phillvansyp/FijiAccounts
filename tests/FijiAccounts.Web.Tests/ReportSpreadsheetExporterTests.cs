using System.IO.Compression;
using System.Text;
using FijiAccounts.Web.Services;

namespace FijiAccounts.Web.Tests;

public sealed class ReportSpreadsheetExporterTests
{
    [Fact]
    public void Builds_a_valid_xlsx_with_report_rows_and_numeric_amounts()
    {
        var content = ReportSpreadsheetExporter.CreateXlsx("Profit & Loss",
        [
            new(["Account", "Oct 2026"], true),
            new(["Insurance", "20,841.99"]),
            new(["Net Profit", "(164,986.84)"], true)
        ]);

        using var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
        Assert.NotNull(archive.GetEntry("[Content_Types].xml"));
        Assert.NotNull(archive.GetEntry("xl/workbook.xml"));
        var sheet = Read(archive, "xl/worksheets/sheet1.xml");
        Assert.Contains("Insurance", sheet);
        Assert.Contains("20841.99", sheet);
        Assert.Contains("-164986.84", sheet);
    }

    [Fact]
    public void Creates_tab_separated_rows_for_google_sheets()
    {
        var text = ReportSpreadsheetExporter.CreateTsv(
        [
            new(["Account", "Amount"], true),
            new(["Utilities:Power", "3,151.35"])
        ]);

        Assert.Equal("Account\tAmount\r\nUtilities:Power\t3,151.35", text);
    }

    private static string Read(ZipArchive archive, string path)
    {
        using var reader = new StreamReader(archive.GetEntry(path)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

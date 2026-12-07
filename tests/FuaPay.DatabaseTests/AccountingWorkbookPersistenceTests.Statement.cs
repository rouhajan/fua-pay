using System.Globalization;
using System.Net;
using System.Security.Cryptography;

using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;

using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Reporting.Infrastructure.Xlsx;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using A = DocumentFormat.OpenXml.Drawing;
using D = DocumentFormat.OpenXml.Drawing.Spreadsheet;

namespace FuaPay.DatabaseTests;

public sealed partial class AccountingWorkbookPersistenceTests
{
    [Fact]
    public async Task DownloadsCompleteStatementWithMixedCreditFundingAndOnlyAuditsTheExport()
    {
        var scenario = new ReportGraph(Guid.NewGuid());
        var directory = Directory.CreateTempSubdirectory("fuapay-f4-http-");
        var templatePath = Path.Combine(directory.FullName, "synthetic-statement.xlsx");
        try
        {
            var template = CreateStatementTemplate();
            await File.WriteAllBytesAsync(templatePath, template);
            await using (var setup = factory.Services.CreateAsyncScope())
            {
                await SeedCanonicalGraphAsync(setup.ServiceProvider, scenario, conflictingReturn: false, printableStatement: true);
            }

            var before = await FinancialFingerprintAsync(scenario);
            var writes = new ReportWriteObserver();
            using var authenticated = CreateApp(scenario.Owner);
            using var app = authenticated.WithWebHostBuilder(builder => builder
                .UseSetting("AccountingWorkbook:ClassroomPrintSourceId", scenario.PrintSource.ToString("D"))
                .UseSetting("AccountingWorkbook:ClassroomServiceUnitId", scenario.HistoricalUnit.ToString("D"))
                .UseSetting("AccountingWorkbook:Statement:TemplatePath", templatePath)
                .UseSetting("AccountingWorkbook:Statement:TemplateSha256", Convert.ToHexString(SHA256.HashData(template)))
                .UseSetting("AccountingWorkbook:Statement:Centres:G24", scenario.AuxiliaryUnit1.ToString("D"))
                .UseSetting("AccountingWorkbook:Statement:Centres:G25", scenario.AuxiliaryUnit2.ToString("D"))
                .UseSetting("AccountingWorkbook:Statement:Centres:G26", scenario.BoundaryUnit.ToString("D"))
                .UseSetting("AccountingWorkbook:Statement:Centres:G27", scenario.HistoricalUnit.ToString("D"))
                .ConfigureTestServices(services =>
                    services.ConfigureDbContext<FuaPayDbContext>(options => options.AddInterceptors(writes))));
            using var client = CreateClient(app, scenario.Owner);
            using var form = new FormUrlEncodedContent([new("WorkbookMonth", "2026-03"),
                new("__RequestVerificationToken", await TokenAsync(client))]);
            using var response = await client.PostAsync(Handler, form);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                response.Content.Headers.ContentType?.MediaType);

            using var stream = new MemoryStream(await response.Content.ReadAsByteArrayAsync());
            using var workbook = SpreadsheetDocument.Open(stream, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(workbook));
            var book = workbook.WorkbookPart!;
            var sheets = book.Workbook!.Sheets!.Elements<Sheet>().ToArray();
            Assert.Equal(8, sheets.Length);
            Assert.Equal("Hlášení tržeb", sheets[^1].Name!.Value);
            var statement = SheetAt(8);
            Assert.Equal("B1:G27", statement.GetFirstChild<SheetDimension>()!.Reference!.Value);
            Assert.Equal("Syntetický výkaz březen 2026", CellAt(statement, "B11").InlineString!.InnerText);
            Assert.Equal([0m, 0m, 0m, 40m, 80m], Enumerable.Range(13, 5).Select(row => MoneyAt(statement, $"G{row}")));
            Assert.Equal(120m, MoneyAt(statement, "G18"));
            Assert.Equal("SUM(G13:G17)", CellAt(statement, "G18").CellFormula!.Text);
            Assert.Equal(OrientationValues.Portrait, statement.GetFirstChild<PageSetup>()!.Orientation!.Value);
            Assert.Contains(SheetAt(6).Descendants<InlineString>(), text => text.InnerText == "Připraveno k tisku");

            var movements = SheetAt(3);
            Assert.DoesNotContain(movements.Descendants<InlineString>(), text => text.InnerText == scenario.SafeQ.ToString("D"));
            var debit = Assert.Single(movements.Descendants<Row>(), row =>
                row.Elements<Cell>().Any(cell => cell.InlineString?.InnerText == scenario.CreditJob.ToString("D")));
            Assert.Equal(40m, MoneyAt(movements, $"K{debit.RowIndex!.Value}"));
            Assert.Equal(-40m, MoneyAt(movements, $"O{debit.RowIndex.Value}"));
            Assert.Equal(-20m, MoneyAt(movements, $"P{debit.RowIndex.Value}"));
            Assert.Equal(before, await FinancialFingerprintAsync(scenario));
            Assert.Equal(1, writes.AuditWrites);
            Assert.Empty(writes.OtherWrites);
            await using var readback = factory.Services.CreateAsyncScope();
            var db = readback.ServiceProvider.GetRequiredService<FuaPayDbContext>();
            var audits = await db.Database.SqlQuery<long>($"""
                SELECT count(*) AS "Value" FROM audit.events
                WHERE actor_user_id = {scenario.Owner} AND action = 'export.accounting-workbook'
                """).SingleAsync();
            Assert.Equal(1, audits);

            Worksheet SheetAt(int number) => ((WorksheetPart)book.GetPartById(sheets[number - 1].Id!)).Worksheet!;
        }
        finally
        {
            try
            {
                await DeleteCanonicalGraphAsync(scenario);
            }
            finally
            {
                File.Delete(templatePath);
                directory.Delete();
            }
        }
    }

    private static Cell CellAt(Worksheet sheet, string address) =>
        Assert.Single(sheet.Descendants<Cell>(), cell => cell.CellReference!.Value == address);

    private static decimal MoneyAt(Worksheet sheet, string address) =>
        decimal.Parse(CellAt(sheet, address).CellValue!.Text, CultureInfo.InvariantCulture);

    private static byte[] CreateStatementTemplate()
    {
        using var buffer = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(buffer, SpreadsheetDocumentType.Workbook))
        {
            var book = document.AddWorkbookPart();
            var sheet = book.AddNewPart<WorksheetPart>();
            book.Workbook = new Workbook(new BookViews(new WorkbookView()), new Sheets(
                new Sheet { SheetId = 1U, Name = "Synthetic", Id = book.GetIdOfPart(sheet) }));
            const string resourcePrefix = "FuaPay.Web.Modules.Reporting.Infrastructure.Xlsx.";
            using (var styles = typeof(AccountingWorkbookWriter).Assembly.GetManifestResourceStream(resourcePrefix + "AccountingWorkbookStyles.xml")!)
            using (var theme = typeof(AccountingWorkbookWriter).Assembly.GetManifestResourceStream(resourcePrefix + "AccountingWorkbookTheme.xml")!)
            {
                book.AddNewPart<WorkbookStylesPart>().FeedData(styles);
                book.AddNewPart<ThemePart>().FeedData(theme);
            }

            var printer = sheet.AddNewPart<SpreadsheetPrinterSettingsPart>();
            using (var printerBytes = new MemoryStream([1, 2, 3]))
            {
                printer.FeedData(printerBytes);
            }
            var drawing = sheet.AddNewPart<DrawingsPart>();
            var image = drawing.AddImagePart(ImagePartType.Emf);
            using (var imageBytes = new MemoryStream([4, 5, 6]))
            {
                image.FeedData(imageBytes);
            }
            drawing.WorksheetDrawing = new D.WorksheetDrawing(new D.TwoCellAnchor(
                new D.FromMarker(new D.ColumnId("0"), new D.ColumnOffset("0"), new D.RowId("0"), new D.RowOffset("0")),
                new D.ToMarker(new D.ColumnId("1"), new D.ColumnOffset("0"), new D.RowId("1"), new D.RowOffset("0")),
                new D.Picture(new D.NonVisualPictureProperties(new D.NonVisualDrawingProperties { Id = 1, Name = "Figure" },
                    new D.NonVisualPictureDrawingProperties()),
                    new D.BlipFill(new A.Blip { Embed = drawing.GetIdOfPart(image) }, new A.Stretch(new A.FillRectangle())),
                    new D.ShapeProperties(new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })),
                new D.ClientData()));

            var rows = new SheetData(
                new Row(Label("B1", "Syntetická předloha")) { RowIndex = 1U },
                new Row(Label("E9", "Datum {date}")) { RowIndex = 9U },
                new Row(Label("B22", "Syntetický výkaz {month}")) { RowIndex = 22U });
            for (var index = 24U; index <= 28; index++)
            {
                rows.Append(new Row(new Cell { CellReference = $"G{index}", StyleIndex = 33U }) { RowIndex = index });
            }
            rows.Append(
                new Row(new Cell(new CellFormula("SUM(G24:G28)")) { CellReference = "G29", StyleIndex = 39U }) { RowIndex = 29U },
                new Row(Label("B38", "Konec výkazu")) { RowIndex = 38U });
            sheet.Worksheet = new Worksheet(new SheetDimension { Reference = "B1:G38" },
                new SheetViews(new SheetView { WorkbookViewId = 0U }),
                new Columns(new Column { Min = 2U, Max = 2U, Width = 32d, CustomWidth = true }), rows,
                new MergeCells(new MergeCell { Reference = "B22:G22" }),
                new PageMargins { Left = 0.7d, Right = 0.7d, Top = 0.75d, Bottom = 0.75d, Header = 0.3d, Footer = 0.3d },
                new PageSetup { PaperSize = 9U, Orientation = OrientationValues.Portrait, Id = sheet.GetIdOfPart(printer) },
                new DocumentFormat.OpenXml.Spreadsheet.Drawing { Id = sheet.GetIdOfPart(drawing) });
        }
        return buffer.ToArray();

        static Cell Label(string address, string text) => new(new InlineString(new Text(text)))
        {
            CellReference = address,
            StyleIndex = 5U,
            DataType = CellValues.InlineString
        };
    }
}

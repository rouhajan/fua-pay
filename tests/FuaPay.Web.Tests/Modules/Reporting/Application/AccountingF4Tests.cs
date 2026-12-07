using System.Security.Cryptography;

using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;

using FuaPay.Web.Modules.Credits.Infrastructure.Persistence;
using FuaPay.Web.Modules.Reporting.Application;
using FuaPay.Web.Modules.Reporting.Infrastructure.Xlsx;
using FuaPay.Web.Modules.ServiceUnits.Infrastructure.Persistence;

using A = DocumentFormat.OpenXml.Drawing;
using D = DocumentFormat.OpenXml.Drawing.Spreadsheet;

namespace FuaPay.Web.Tests.Modules.Reporting.Application;

public sealed partial class AccountingWorkbookTests
{
    [Fact]
    public void MissingTemplateStillProducesAnExplicitlyIncompleteEighthSheet()
    {
        var report = new AccountingReportBuilder(Example(), Id(61)).Build();
        using var stream = new BoundedWorkbookStream();
        new AccountingWorkbookWriter(report, CancellationToken.None).Write(stream);
        stream.Position = 0;
        using var document = SpreadsheetDocument.Open(stream, false);

        var sheets = document.WorkbookPart!.Workbook!.Sheets!.Elements<Sheet>().ToArray();
        Assert.Equal(8, sheets.Length);
        Assert.Equal("Hlášení tržeb", sheets[^1].Name!.Value);
        Assert.Contains("NEÚPLNÉ", Value(ReadSheet(document, 8), "A4"));
        Assert.Contains(ReadSheet(document, 6).Descendants<InlineString>(), text => text.InnerText == "STATEMENT_TEMPLATE");
        Assert.DoesNotContain(ReadSheet(document, 8).Descendants<Cell>(), cell => cell.CellFormula is not null);
    }

    [Fact]
    public void ReplaysHistoricalEvidenceByAccountAndMapsMixedClassroomDebitExactlyOnce()
    {
        var source = FundedExample();
        var report = new AccountingReportBuilder(source, Id(61), Id(62)).Build();

        Assert.Empty(report.Allocation.Problems);
        Assert.Equal(30_000, report.Opening);
        Assert.Equal(42_000, report.Closing);
        Assert.Equal(39_000, report.Allocation.Accounts[Id(1)].Closing.Other);
        Assert.Equal(new AccountingFunding(7_000, 20_000), report.Allocation.Accounts[Id(1)].Opening);
        Assert.Equal(new AccountingFunding(3_000, 0), report.Allocation.Accounts[Id(3)].Closing);
        Assert.Equal(1, report.CarriedAccounts);
        Assert.Equal(2, report.Balances.Select(balance => balance.AccountId).Distinct().Count());
        Assert.Single(report.Balances.Select(balance => balance.Party).Distinct());
        Assert.Equal(19_000, report.Allocation.NetOtherChange);
        Assert.Equal(26_000, report.NetCard);
        var classroom = Assert.Single(report.Allocation.Events.Values, item => item.Classroom);
        Assert.Equal(Id(62), classroom.UnitId);
        Assert.Equal(2_000, classroom.Gross);
        Assert.Equal(1_000, classroom.Historical);
        Assert.Equal(1_000, classroom.Entitlement);
        Assert.Equal(7_000, report.Allocation.Events.Values.Sum(item => item.Entitlement));
        Assert.Equal(4_000, report.Allocation.Events.Values.Sum(item => item.Returned));
        Assert.Equal(2, report.Allocation.Events.Values.Count(item => item.OriginalOperationId == Id(13) && item.Returned > 0));
        Assert.Equal(new AccountingFunding(0, 20_000), report.Allocation.Movements[Id(22)].CardReturned);
        Assert.DoesNotContain(report.Allocation.Movements.Keys, id => id == Id(46));
    }

    [Fact]
    public void NextMonthRefundRestoresOriginalMixedSplitAndCannotRestoreItTwice()
    {
        var source = FundedExample(historical: 4_000);
        var april = AccountingPeriod.Parse("2026-04", null, null)!;
        var report = new AccountingReportBuilder(source with
        {
            Period = april,
            CapturedAt = april.Until.AddDays(2),
            Cutoff = april.Until,
            RawTotals = new(0, 0, 0, 0),
            Jobs = source.Jobs.Where(job => job.Id != Id(41)).ToArray(),
            HistoricalEvidence = source.HistoricalEvidence! with { Jobs = source.Jobs.Where(job => job.Id == Id(41)).ToArray() }
        }, Id(61), Id(62)).Build();
        // The period graph includes the original job for a completed current-month credit return.
        Assert.Contains(report.Problems, item => item.Code == "CENTRE_RETURN");
        Assert.Equal(new AccountingFunding(4_000, 2_000), report.Allocation.Movements[Id(26)].Restored);

        var aprilSource = source with
        {
            Period = april,
            CapturedAt = april.Until.AddDays(2),
            Cutoff = april.Until,
            RawTotals = new(0, 0, 0, 0)
        };
        report = new AccountingReportBuilder(aprilSource, Id(61), Id(62)).Build();
        Assert.Empty(report.Allocation.Problems);
        var entry = Assert.Single(report.Allocation.Events.Values);
        Assert.Equal(Id(41), entry.OriginalOperationId);
        Assert.Equal(6_000, entry.Returned);
        Assert.Equal(4_000, entry.HistoricalRestored);
        Assert.Equal(-2_000, entry.Entitlement);
        Assert.Equal(2_000, report.Allocation.NetOtherChange);
        Assert.Equal(0, report.NetCard);

        var extra = Move(66, 34, 6_000, 8, 48_000);
        var current = aprilSource.Accounts[0];
        current.BalanceMinorUnits += 6_000;
        aprilSource.Movements.Single(item => item.OperationId == Id(46)).Sequence++;
        aprilSource.Movements.Single(item => item.OperationId == Id(46)).BalanceAfterMinorUnits += 6_000;
        var duplicate = aprilSource with
        {
            Movements = [.. aprilSource.Movements, extra],
            Returns = [.. aprilSource.Returns, Return(66, 2, 34, 6_000, job: 41)]
        };
        var refused = new AccountingReportBuilder(duplicate, Id(61), Id(62)).Build();
        Assert.True(refused.LedgerComplete);
        Assert.Contains(refused.Allocation.Problems, item => item.Code == "ALLOCATION_ORIGIN" && item.Id == Id(66));
    }

    [Fact]
    public void UnknownFundingBrokenHistoryAndUnmappedPrintAreExplicitAndKeepCardTotals()
    {
        var source = FundedExample();
        var report = new AccountingReportBuilder(source with { HistoricalEvidence = null }, Id(61), Id(62)).Build();
        Assert.Contains(report.Allocation.Problems, item => item.Code == "ALLOCATION_ORIGIN" && item.Id == Id(43));
        Assert.True(report.LedgerComplete);
        Assert.Equal(26_000, report.NetCard);

        report = new AccountingReportBuilder(source, Id(61), Id(99)).Build();
        Assert.Contains(report.Allocation.Problems, item => item.Code == "ALLOCATION_CENTRE" && item.Id == Id(61));
        Assert.Null(report.Allocation.Events[Id(42)].UnitId);
        Assert.Equal(2_000, report.Allocation.Events[Id(42)].Gross);
        source.Movements.Single(item => item.OperationId == Id(43)).Sequence = 0;
        report = new AccountingReportBuilder(source, Id(61), Id(62)).Build();
        Assert.Contains(report.Allocation.Problems, item => item.Code == "ALLOCATION_HISTORY");
        Assert.False(report.LedgerComplete);
        Assert.Equal(26_000, report.NetCard);
    }

    [Fact]
    public void MissingHistoryAtTheEvidenceLimitKeepsCanonicalBalancesAndWithholdsEntitlement()
    {
        var report = new AccountingReportBuilder(FundedExample() with { HistoricalEvidenceLimitReached = true }, Id(61), Id(62)).Build();
        Assert.True(report.LedgerComplete);
        Assert.Equal(42_000, report.Closing);
        Assert.Equal(26_000, report.NetCard);
        Assert.Empty(report.Allocation.Accounts);
        Assert.Null(report.Allocation.Events[Id(42)].Entitlement);
        Assert.Contains(report.Allocation.Problems, item => item.Code == "ALLOCATION_HISTORY");
    }

    [Fact]
    public void HistoricalFundingCannotBeInferredFromAnUnprovenSafeQCommand()
    {
        var source = FundedExample();
        source.HistoricalEvidence!.SafeQTransfers.First().SnapshotSha256 = "synthetic-invalid";
        var report = new AccountingReportBuilder(source, Id(61), Id(62)).Build();
        Assert.True(report.LedgerComplete);
        Assert.Contains(report.Allocation.Problems, item => item.Code == "ALLOCATION_ORIGIN" && item.Id == Id(43));
    }

    [Fact]
    public void CardReturnCannotUseSafeQToCoverPooledOtherBalanceUnderflow()
    {
        var source = FundedExample();
        var historicalPrint = Move(42, 0, -2_000, 2, 18_000);
        historicalPrint.RecordedAt = At(0).AddMinutes(1);
        source.Prints.Single().StateChangedAt = historicalPrint.RecordedAt;
        var safeQ = Move(43, 0, 7_000, 3, 25_000);
        safeQ.RecordedAt = At(0).AddMinutes(2);
        var revised = source with
        {
            Movements = [Move(12, 0, 20_000, 1, 20_000), historicalPrint, safeQ, Move(22, 2, -20_000, 4, 5_000),
                Move(11, 3, 40_000, 5, 45_000), Move(41, 5, -6_000, 6, 39_000),
                .. source.Movements.Where(item => item.OperationId is var id && (id == Id(26) || id == Id(46) || id == Id(47)))],
            Returns = [Return(22, 3, 2, 20_000, payment: 12), .. source.Returns.Where(item => item.Id != Id(22))],
            Attempts = [Attempt(32, 22, 12, 2, operation: 1), .. source.Attempts.Where(item => item.Id != Id(32))]
        };
        var report = new AccountingReportBuilder(revised, Id(61), Id(62)).Build();
        Assert.True(report.LedgerComplete);
        Assert.Equal(26_000, report.NetCard);
        Assert.Contains(report.Allocation.Problems, item => item.Code == "ALLOCATION_BALANCE" && item.Id == Id(22));
    }

    [Theory]
    [InlineData("duplicate-mapping", "STATEMENT_CENTRES")]
    [InlineData("partial", "STATEMENT_PERIOD")]
    [InlineData("bank-conflict", "STATEMENT_EVIDENCE")]
    public void IncompleteStatementInputsAreDiagnosed(string scenario, string code)
    {
        var source = FundedExample();
        var mapping = Mapping();
        switch (scenario)
        {
            case "duplicate-mapping": mapping["G26"] = mapping["G27"]; break;
            case "partial": source = source with { CapturedAt = source.Period.Until.AddDays(-1), Cutoff = source.Period.Until.AddDays(-1) }; break;
            case "bank-conflict": source = source with { Recoveries = [new(Id(12), (int)FuaPay.Web.Modules.Payments.Domain.PaymentReconciliationState.RequiresAttention)] }; break;
        }
        var report = new AccountingReportBuilder(source, Id(61), Id(62)).Build();
        var issues = new List<AccountingProblem>();
        Assert.Null(AccountingStatement.Build(report, mapping, issues));
        Assert.Contains(issues, item => item.Code == code);
    }

    [Fact]
    public void ReadyStatementCompactsTheLayoutAndPreservesStylesArtworkAndPrinting()
    {
        var report = new AccountingReportBuilder(FundedExample(), Id(61), Id(62)).Build();
        var templateBytes = Template();
        var template = PrivateStatementTemplate.FromBytes(templateBytes, Convert.ToHexString(SHA256.HashData(templateBytes)));
        Assert.NotNull(template);
        var issues = new List<AccountingProblem>();
        var amounts = Assert.IsType<AccountingStatementAmounts>(AccountingStatement.Build(report, Mapping(), issues));
        Assert.Equal([6_000, 0, 0, 1_000, 19_000], amounts.Noncash);

        using var stream = new BoundedWorkbookStream();
        new AccountingWorkbookWriter(report, CancellationToken.None, Mapping(), template).Write(stream);
        stream.Position = 0;
        using var document = SpreadsheetDocument.Open(stream, false);
        var book = document.WorkbookPart!;
        var statement = WorksheetPartAt(book, 8);
        Assert.Equal("Card březen 2026", Value(statement.Worksheet!, "B11"));
        Assert.Equal("Statement 3. 4. 2026", Value(statement.Worksheet!, "E9"));
        Assert.Equal("Static heading", Value(statement.Worksheet!, "B1"));
        Assert.Equal("Static footer", Value(statement.Worksheet!, "C27"));
        Assert.Equal("B1:G27", statement.Worksheet!.GetFirstChild<SheetDimension>()!.Reference!.Value);
        Assert.Equal("B11", statement.Worksheet.Descendants<Selection>().Single().ActiveCell!.Value);
        Assert.Equal(15d, statement.Worksheet.Descendants<Row>().Single(row => row.RowIndex!.Value == 11).Height!.Value);
        Assert.Equal(20d, statement.Worksheet.Descendants<Row>().Single(row => row.RowIndex!.Value == 13).Height!.Value);
        Assert.DoesNotContain(statement.Worksheet.Descendants<Text>(), text => text.Text == "Removed block");
        Assert.Null(book.SharedStringTablePart);
        Assert.Equal([60m, 0m, 0m, 10m, 190m], Enumerable.Range(13, 5).Select(row => Number(statement.Worksheet!, $"G{row}")));
        Assert.Equal(260m, Number(statement.Worksheet!, "G18"));
        Assert.Equal("SUM(G13:G17)", Assert.Single(statement.Worksheet.Descendants<CellFormula>()).Text);
        Assert.Equal(1U, CellAt(statement.Worksheet!, "G18").StyleIndex!.Value);
        var styles = book.WorkbookStylesPart!.Stylesheet!;
        var customNumber = styles.CellFormats!.Elements<CellFormat>()
            .ElementAt((int)CellAt(ReadSheet(document, 1), "E6").StyleIndex!.Value).NumberFormatId!.Value;
        Assert.NotEqual(164U, customNumber);
        Assert.Equal("0.000", styles.NumberingFormats!.Elements<NumberingFormat>().Single(row => row.NumberFormatId!.Value == 164U).FormatCode!.Value);
        Assert.Equal(OrientationValues.Portrait, statement.Worksheet!.GetFirstChild<PageSetup>()!.Orientation!.Value);
        Assert.Equal(1.25, statement.Worksheet.GetFirstChild<PageMargins>()!.Top!.Value);
        Assert.Equal(["B11:G11", "B13:C13"], statement.Worksheet.GetFirstChild<MergeCells>()!
            .Elements<MergeCell>().Select(merge => merge.Reference!.Value));
        Assert.Equal("44", statement.Worksheet.GetFirstChild<Columns>()!.GetFirstChild<Column>()!.Width!.InnerText);
        Assert.Equal(new byte[] { 70, 52, 1, 2 }, Bytes(statement.Parts.Select(row => row.OpenXmlPart).OfType<SpreadsheetPrinterSettingsPart>().Single()));
        Assert.Equal(new byte[] { 11, 12, 13 }, Bytes(statement.DrawingsPart!.ImageParts.Single()));
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(document).Select(row => row.Description));
        var centre = ReadSheet(document, 7);
        var parent = Assert.Single(centre.Descendants<Row>(), row => row.Elements<Cell>().Any(cell => cell.InlineString?.InnerText == "PLTF"));
        Assert.Equal(20m, Number(centre, $"E{parent.RowIndex!.Value}"));
        Assert.Equal(10m, Number(centre, $"M{parent.RowIndex!.Value}"));
        Assert.Equal(20m, Number(centre, $"N{parent.RowIndex!.Value}"));
        Assert.Contains(centre.Descendants<Hyperlink>(), link => link.Location!.Value!.StartsWith("'Pohyby kreditu'!", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("old-cache")]
    [InlineData("extra-formula")]
    [InlineData("external")]
    [InlineData("crossing-merge")]
    public void UnsafeTemplateIsWithheldWithoutDiscardingTheFinancialWorkbook(string variant)
    {
        var report = new AccountingReportBuilder(FundedExample(), Id(61), Id(62)).Build();
        var bytes = Template(variant);
        Assert.Null(PrivateStatementTemplate.FromBytes(bytes, new string('0', 64)));
        var template = PrivateStatementTemplate.FromBytes(bytes, Convert.ToHexString(SHA256.HashData(bytes)));
        using var stream = new BoundedWorkbookStream();
        new AccountingWorkbookWriter(report, CancellationToken.None, Mapping(), template).Write(stream);
        stream.Position = 0;
        using var document = SpreadsheetDocument.Open(stream, false);
        Assert.Contains("NEÚPLNÉ", Value(ReadSheet(document, 8), "A4"));
        Assert.Contains(ReadSheet(document, 6).Descendants<InlineString>(), text => text.InnerText == "STATEMENT_TEMPLATE");
        Assert.Equal(260m, Number(ReadSheet(document, 2), "G9"));
    }

    private static Dictionary<string, Guid?> Mapping() => new()
    {
        ["G24"] = Id(60),
        ["G25"] = Id(71),
        ["G26"] = Id(72),
        ["G27"] = Id(62)
    };

    private static AccountingSnapshot FundedExample(long historical = 7_000)
    {
        var source = Example();
        var atRefund = At(33);
        source.Returns.Single(item => item.Id == Id(26)).CompletedAt = atRefund;
        source.Returns.Single(item => item.Id == Id(26)).RequestedAt = atRefund.AddHours(-1);
        source.Accounts[0].BalanceMinorUnits = historical + 37_000;
        source.Accounts[1].BalanceMinorUnits = 3_000;
        source.Users[1].DisplayName = source.Users[0].DisplayName;
        source.Users[1].Email = source.Users[0].Email;
        var safe = Move(43, 0, historical, 1, historical);
        var carried = Move(47, 0, 3_000, 1, 3_000);
        carried.AccountId = Id(3);
        var future = Move(46, 90, -1_000, 8, historical + 37_000);
        return source with
        {
            Movements = [safe, Move(12, 0, 20_000, 2, historical + 20_000),
                Move(11, 3, 40_000, 3, historical + 60_000), Move(22, 4, -20_000, 4, historical + 40_000),
                Move(41, 5, -6_000, 5, historical + 34_000), Move(42, 6, -2_000, 6, historical + 32_000),
                Move(26, 33, 6_000, 7, historical + 38_000), future, carried],
            SafeQTransfers = [],
            ManualTopUps = [],
            Adjustments = [],
            Units = [.. source.Units,
                new ServiceUnitEntity { Id = Id(71), Code = "SYN1", DisplayName = "Synthetic 1" },
                new ServiceUnitEntity { Id = Id(72), Code = "SYN2", DisplayName = "Synthetic 2" }],
            HistoricalEvidence = new([], [], [], [], [], [], [], [],
                [SafeQ(43, 2, historical), SafeQ(47, 4, 3_000)], [], [])
        };

        static LegacySafeQCreditTransferEntity SafeQ(int operation, int owner, long amount) => new()
        {
            CommandId = Id(operation),
            OwnerId = Id(owner),
            AdministratorUserId = Id(73),
            AmountMinorUnits = amount,
            AcceptedAt = At(0),
            SnapshotSha256 = new string('A', 64),
            SafeQUserId = $"synthetic-{owner}"
        };
    }

    private static byte[] Template(string? variant = null)
    {
        using var stream = new MemoryStream();
        using (var doc = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var book = doc.AddWorkbookPart();
            var sheet = book.AddNewPart<WorksheetPart>();
            book.Workbook = new Workbook(new BookViews(new WorkbookView()), new Sheets(
                new Sheet { SheetId = 1U, Name = "Synthetic", Id = book.GetIdOfPart(sheet) }));
            using (var theme = typeof(AccountingWorkbookWriter).Assembly.GetManifestResourceStream(
                "FuaPay.Web.Modules.Reporting.Infrastructure.Xlsx.AccountingWorkbookTheme.xml")!)
            {
                book.AddNewPart<ThemePart>().FeedData(theme);
            }
            book.AddNewPart<WorkbookStylesPart>().Stylesheet = new Stylesheet(
                new NumberingFormats(new NumberingFormat { NumberFormatId = 164, FormatCode = "0.000" }) { Count = 1 },
                new Fonts(new Font(new FontName { Val = "Arial" })) { Count = 1 },
                new Fills(new Fill(new PatternFill())) { Count = 1 },
                new Borders(new Border()) { Count = 1 },
                new CellStyleFormats(new CellFormat()) { Count = 1 },
                new CellFormats(new CellFormat(), new CellFormat { NumberFormatId = 164, ApplyNumberFormat = true }) { Count = 2 });
            book.AddNewPart<SharedStringTablePart>().SharedStringTable = new SharedStringTable(
                new SharedStringItem(new Text("Static heading")), new SharedStringItem(new Text("Removed block")),
                new SharedStringItem(new Text("Card {month}")), new SharedStringItem(new Text("Statement {date}")),
                new SharedStringItem(new Text("Static footer")));
            var printer = sheet.AddNewPart<SpreadsheetPrinterSettingsPart>();
            printer.FeedData(new MemoryStream([70, 52, 1, 2]));
            var drawing = sheet.AddNewPart<DrawingsPart>();
            var image = drawing.AddImagePart(ImagePartType.Emf);
            image.FeedData(new MemoryStream([11, 12, 13]));
            drawing.WorksheetDrawing = new D.WorksheetDrawing(new D.TwoCellAnchor(
                new D.FromMarker(new D.ColumnId("0"), new D.ColumnOffset("0"), new D.RowId("0"), new D.RowOffset("0")),
                new D.ToMarker(new D.ColumnId("1"), new D.ColumnOffset("0"), new D.RowId("1"), new D.RowOffset("0")),
                new D.Picture(new D.NonVisualPictureProperties(new D.NonVisualDrawingProperties { Id = 1, Name = "Synthetic graphic" },
                    new D.NonVisualPictureDrawingProperties()),
                    new D.BlipFill(new A.Blip { Embed = drawing.GetIdOfPart(image) }, new A.Stretch(new A.FillRectangle())),
                    new D.ShapeProperties(new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })),
                new D.ClientData()));

            var rows = new SheetData();
            for (var index = 1; index <= 38; index++)
            {
                var row = new Row { RowIndex = (uint)index, Height = index == 22 ? 15 : index == 24 ? 20 : 14.5, CustomHeight = true };
                switch (index)
                {
                    case 1: row.Append(Shared("B1", 0)); break;
                    case 9: row.Append(Shared("E9", 3)); break;
                    case 11 or 16: row.Append(Shared($"B{index}", 1)); break;
                    case 22: row.Append(Shared("B22", 2)); break;
                    case 29: row.Append(Total("G29", "SUM(G24:G28)")); break;
                    case >= 24 and <= 28:
                        row.Append(new Cell { CellReference = $"G{index}", StyleIndex = 1 }); break;
                    case 32 when variant == "extra-formula":
                        row.Append(Total("G32", "1+1")); break;
                    case 38: row.Append(Shared("C38", 4)); break;
                }
                rows.Append(row);
            }
            var merges = new MergeCells(new MergeCell { Reference = "B11:G11" }, new MergeCell { Reference = "B16:C16" },
                new MergeCell { Reference = "B22:G22" }, new MergeCell { Reference = "B24:C24" });
            if (variant == "crossing-merge")
            {
                merges.Append(new MergeCell { Reference = "E9:G11" });
            }
            sheet.Worksheet = new Worksheet(new SheetDimension { Reference = "B1:G38" },
                new SheetViews(new SheetView(new Selection { ActiveCell = "H27", SequenceOfReferences = new() { InnerText = "H27" } })
                { WorkbookViewId = 0U }), new SheetFormatProperties { DefaultRowHeight = 14.5 },
                new Columns(new Column { Min = 2U, Max = 2U, Width = 44, CustomWidth = true }), rows,
                merges,
                new PageMargins { Left = 0.7, Right = 0.7, Top = 1.25, Bottom = 0.8, Header = 0.3, Footer = 0.3 },
                new PageSetup { PaperSize = 9, Orientation = OrientationValues.Portrait, Id = sheet.GetIdOfPart(printer) },
                new DocumentFormat.OpenXml.Spreadsheet.Drawing { Id = sheet.GetIdOfPart(drawing) });
            if (variant == "external")
            {
                sheet.AddHyperlinkRelationship(new Uri("https://example.test/"), true);
            }
        }
        return stream.ToArray();

        static Cell Shared(string address, int index) => new()
        {
            CellReference = address,
            StyleIndex = 1U,
            DataType = CellValues.SharedString,
            CellValue = new CellValue(index)
        };
        Cell Total(string address, string formula) => new()
        {
            CellReference = address,
            StyleIndex = 1U,
            CellFormula = new CellFormula(formula),
            CellValue = variant == "old-cache" ? new CellValue(99) : null
        };
    }

    private static WorksheetPart WorksheetPartAt(WorkbookPart part, int index) =>
        (WorksheetPart)part.GetPartById(part.Workbook!.Sheets!.Elements<Sheet>().ElementAt(index - 1).Id!);

    private static Cell CellAt(Worksheet sheet, string address) =>
        sheet.Descendants<Cell>().Single(cell => cell.CellReference!.Value == address);

    private static byte[] Bytes(OpenXmlPart part)
    {
        using var stream = part.GetStream();
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }
}

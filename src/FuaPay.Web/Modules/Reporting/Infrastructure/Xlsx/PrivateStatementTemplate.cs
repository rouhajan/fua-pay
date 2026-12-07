using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

using FuaPay.Web.Modules.Reporting.Application;

using Drawing = DocumentFormat.OpenXml.Drawing.Spreadsheet;

namespace FuaPay.Web.Modules.Reporting.Infrastructure.Xlsx;

internal sealed class PrivateStatementTemplate
{
    private const int FileLimit = 1024 * 1024;
    private const int InflatedLimit = 4 * FileLimit;
    private const int TemplateRows = 38;
    private const int FirstRemovedRow = 11;
    private const int FirstBodyRow = 22;
    private const int RemovedRows = FirstBodyRow - FirstRemovedRow;
    internal const int MaximumOutputRows = TemplateRows - RemovedRows;
    private const string RelationshipNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRelationshipNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string SheetName = "Hlášení tržeb";
    private static readonly string[] NoncashCells = [.. AccountingStatement.CentreCells, "G28"];
    private static readonly CultureInfo Czech = CultureInfo.GetCultureInfo("cs-CZ");
    private readonly byte[] _bytes;

    private PrivateStatementTemplate(byte[] bytes) => _bytes = bytes;

    public static PrivateStatementTemplate? Load(string? path, string? sha256, CancellationToken token)
    {
        if (path is null || !Path.IsPathFullyQualified(path))
        {
            return null;
        }

        try
        {
            token.ThrowIfCancellationRequested();
            using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > FileLimit)
            {
                return null;
            }

            var bytes = new byte[checked((int)file.Length)];
            file.ReadExactly(bytes);
            return file.ReadByte() == -1 ? FromBytes(bytes, sha256) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static PrivateStatementTemplate? FromBytes(byte[] bytes, string? sha256) =>
        bytes.Length is > 0 and <= FileLimit && sha256 is { Length: 64 } &&
        string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), sha256, StringComparison.OrdinalIgnoreCase)
            ? new((byte[])bytes.Clone()) : null;

    public SpreadsheetDocument? Prepare(AccountingPeriod period, AccountingStatementAmounts amounts, CancellationToken token)
    {
        SpreadsheetDocument? document = null;
        try
        {
            var copy = new MemoryStream();
            copy.Write(_bytes);
            copy.Position = 0;
            if (!CheckZip(copy, token))
            {
                copy.Dispose();
                return null;
            }

            copy.Position = 0;
            document = SpreadsheetDocument.Open(copy, true, new OpenSettings { MaxCharactersInPart = InflatedLimit });
            if (!Validate(document, out var cells, out var sheet))
            {
                return null;
            }

            token.ThrowIfCancellationRequested();
            var month = period.Start.ToString("MMMM yyyy", Czech);
            SetText(cells["B22"], cells["B22"].InlineString!.InnerText.Replace("{month}", month, StringComparison.Ordinal));
            SetText(cells["E9"], cells["E9"].InlineString!.InnerText.Replace("{date}",
                amounts.StatementDate.ToString("d. M. yyyy", Czech), StringComparison.Ordinal));
            for (var index = 0; index < NoncashCells.Length; index++)
            {
                SetNumber(cells[NoncashCells[index]], amounts.Noncash[index]);
            }
            SetNumber(cells["G29"], amounts.Noncash.Sum());
            cells["G29"].CellFormula!.Text = "SUM(G13:G17)";

            var worksheet = sheet.Worksheet!;
            if (!CompactLayout(worksheet))
            {
                return null;
            }

            foreach (var view in worksheet.GetFirstChild<SheetViews>()!.Elements<SheetView>())
            {
                view.TabSelected = false;
                view.WorkbookViewId = 0;
                view.TopLeftCell = null;
                foreach (var selection in view.Elements<Selection>())
                {
                    selection.ActiveCell = "B11";
                    selection.ActiveCellId = null;
                    selection.SequenceOfReferences = new() { InnerText = "B11" };
                }
            }
            worksheet.Save();

            var prepared = document;
            document = null;
            return prepared;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or XmlException or
            OpenXmlPackageException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            return null;
        }
        finally
        {
            document?.Dispose();
        }
    }

    public static void Append(WorkbookPart destination, SpreadsheetDocument template)
    {
        var source = template.WorkbookPart!;
        var worksheet = destination.AddPart(source.WorksheetParts.Single());
        destination.Workbook!.Sheets!.Append(new Sheet
        {
            SheetId = 8,
            Name = SheetName,
            Id = destination.GetIdOfPart(worksheet)
        });
    }

    private static bool CheckZip(Stream copy, CancellationToken token)
    {
        using var zip = new ZipArchive(copy, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count is < 8 or > 24 || zip.Entries.Sum(entry => entry.Length) > InflatedLimit ||
            zip.Entries.Select(entry => entry.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != zip.Entries.Count)
        {
            return false;
        }

        var buffer = new byte[8_192];
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.FullName.Contains("..", StringComparison.Ordinal) || entry.FullName.Contains('\\') ||
                entry.FullName.StartsWith('/') || entry.FullName.Contains('%'))
            {
                return false;
            }

            using (var input = entry.Open())
            {
                int read;
                while ((read = input.Read(buffer)) != 0)
                {
                    if ((expanded += read) > InflatedLimit)
                    {
                        return false;
                    }
                    token.ThrowIfCancellationRequested();
                }
            }

            if (entry.FullName == "[Content_Types].xml")
            {
                using var input = entry.Open();
                var types = ReadXml(input).Root!.Elements().Select(row => (string?)row.Attribute("ContentType"));
                if (types.Any(type => type is not (
                    "application/xml" or "application/vnd.openxmlformats-package.relationships+xml" or
                    "application/vnd.openxmlformats-package.core-properties+xml" or
                    "application/vnd.openxmlformats-officedocument.extended-properties+xml" or
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml" or
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml" or
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml" or
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.calcChain+xml" or
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml" or
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.printerSettings" or
                    "application/vnd.openxmlformats-officedocument.theme+xml" or
                    "application/vnd.openxmlformats-officedocument.drawing+xml" or "image/x-emf" or "image/emf")))
                {
                    return false;
                }
            }
            else if (entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
            {
                using var input = entry.Open();
                if (ReadXml(input).Root!.Elements().Any(link =>
                    (string?)link.Attribute("TargetMode") is not (null or "Internal") ||
                    !IsAllowedRelationship((string?)link.Attribute("Type"))))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static XDocument ReadXml(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = InflatedLimit
        });
        return XDocument.Load(reader);
    }

    private static bool IsAllowedRelationship(string? type) =>
        type == PackageRelationshipNamespace + "/metadata/core-properties" ||
        (type is not null && type.StartsWith(RelationshipNamespace + "/", StringComparison.Ordinal) &&
            type[(RelationshipNamespace.Length + 1)..] is "officeDocument" or "extended-properties" or
                "worksheet" or "styles" or "theme" or "sharedStrings" or "calcChain" or "image" or "drawing" or "printerSettings");

    private static bool Validate(SpreadsheetDocument document, out Dictionary<string, Cell> cells, out WorksheetPart sheetPart)
    {
        cells = new(StringComparer.Ordinal);
        sheetPart = null!;
        if (document.DocumentType != SpreadsheetDocumentType.Workbook ||
            document.WorkbookPart is not { Workbook: { } workbook } part ||
            part.WorksheetParts.ToArray() is not [var worksheetPart] ||
            workbook.Sheets?.Elements<Sheet>().ToArray() is not [var sheet] ||
            sheet.Id?.Value is not { } sheetId || part.GetIdOfPart(worksheetPart) != sheetId ||
            workbook.WorkbookProperties?.Date1904?.Value is true || workbook.DefinedNames?.HasChildren == true ||
            part.ThemePart?.Theme is null || part.WorkbookStylesPart?.Stylesheet is not { CellFormats: { } formats } styles ||
            !ValidateStyles(styles) ||
            worksheetPart.Worksheet is not { } worksheet || !ValidateLayout(worksheetPart, formats.ChildElements.Count))
        {
            return false;
        }

        var strings = part.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>().ToArray() ?? [];
        foreach (var row in worksheet.GetFirstChild<SheetData>()!.Elements<Row>())
        {
            if (row.RowIndex?.Value is not (>= 1 and <= TemplateRows))
            {
                return false;
            }
            if (row.RowIndex.Value is >= FirstRemovedRow and < FirstBodyRow)
            {
                continue;
            }
            if (row.StyleIndex?.Value >= formats.ChildElements.Count)
            {
                return false;
            }
            foreach (var cell in row.Elements<Cell>())
            {
                if (cell.CellReference?.Value is not { Length: 2 or 3 } address || address[0] is < 'A' or > 'G' ||
                    address != FormattableString.Invariant($"{address[0]}{row.RowIndex.Value}") ||
                    cell.StyleIndex?.Value >= formats.ChildElements.Count || !cells.TryAdd(address, cell) ||
                    !ValidateCell(cell, address, strings))
                {
                    return false;
                }
            }
        }

        sheetPart = worksheetPart;
        var templateCells = cells;
        return NoncashCells.Append("G29")
            .All(address => templateCells.TryGetValue(address, out var cell) && cell.StyleIndex is not null) &&
            HasPlaceholder(cells, "B22", "{month}") && HasPlaceholder(cells, "E9", "{date}");
    }

    private static bool CompactLayout(Worksheet worksheet)
    {
        var merges = worksheet.GetFirstChild<MergeCells>()!;
        foreach (var merge in merges.Elements<MergeCell>().ToArray())
        {
            if (merge.Reference?.Value?.Split(':') is not [var first, var last] ||
                !TryCellRow(first, out var firstRow) || !TryCellRow(last, out var lastRow) || firstRow > lastRow ||
                (firstRow < FirstRemovedRow && lastRow >= FirstRemovedRow) ||
                (firstRow < FirstBodyRow && lastRow >= FirstBodyRow))
            {
                return false;
            }
            if (firstRow >= FirstBodyRow)
            {
                merge.Reference = FormattableString.Invariant($"{first[0]}{firstRow - RemovedRows}:{last[0]}{lastRow - RemovedRows}");
            }
            else if (firstRow >= FirstRemovedRow)
            {
                merge.Remove();
            }
        }
        merges.Count = (uint)merges.ChildElements.Count;
        if (!merges.HasChildren)
        {
            merges.Remove();
        }

        foreach (var row in worksheet.GetFirstChild<SheetData>()!.Elements<Row>().ToArray())
        {
            var index = row.RowIndex!.Value;
            if (index >= FirstBodyRow)
            {
                row.RowIndex = index - RemovedRows;
                foreach (var cell in row.Elements<Cell>())
                {
                    cell.CellReference = FormattableString.Invariant($"{cell.CellReference!.Value![0]}{row.RowIndex.Value}");
                }
            }
            else if (index >= FirstRemovedRow)
            {
                row.Remove();
            }
        }
        worksheet.GetFirstChild<SheetDimension>()!.Reference = FormattableString.Invariant($"B1:G{MaximumOutputRows}");
        return true;
    }

    private static bool TryCellRow(string address, out uint row)
    {
        row = 0;
        return address.Length is 2 or 3 && address[0] is >= 'A' and <= 'G' &&
            uint.TryParse(address.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out row) &&
            row is >= 1 and <= TemplateRows;
    }

    private static bool ValidateStyles(Stylesheet styles)
    {
        var fonts = styles.Fonts?.ChildElements.Count ?? 0;
        var fills = styles.Fills?.ChildElements.Count ?? 0;
        var borders = styles.Borders?.ChildElements.Count ?? 0;
        var bases = styles.CellStyleFormats?.Elements<CellFormat>().ToArray() ?? [];
        var numbers = styles.NumberingFormats?.Elements<NumberingFormat>().Select(item => item.NumberFormatId?.Value).ToArray() ?? [];
        return fonts > 0 && fills > 0 && borders > 0 && bases.Length > 0 &&
            numbers.All(number => number is >= 164 and <= 65_000) && numbers.Distinct().Count() == numbers.Length &&
            styles.CellFormats!.Elements<CellFormat>().Concat(bases).All(format =>
                (format.FontId?.Value ?? 0) < fonts && (format.FillId?.Value ?? 0) < fills &&
                (format.BorderId?.Value ?? 0) < borders && (format.FormatId?.Value ?? 0) < bases.Length &&
                (format.NumberFormatId?.Value is null or < 164 || numbers.Contains(format.NumberFormatId.Value)));
    }

    private static bool ValidateLayout(WorksheetPart part, int styleCount)
    {
        var sheet = part.Worksheet!;
        if (sheet.ChildElements.Any(element => element is not (SheetProperties or SheetDimension or SheetViews or
            SheetFormatProperties or Columns or SheetData or MergeCells or PrintOptions or PageMargins or PageSetup or
            HeaderFooter or DocumentFormat.OpenXml.Spreadsheet.Drawing)) ||
            sheet.GetFirstChild<SheetDimension>()?.Reference?.Value != FormattableString.Invariant($"B1:G{TemplateRows}") ||
            sheet.GetFirstChild<SheetData>() is null || sheet.GetFirstChild<SheetViews>() is not { } views ||
            views.Descendants<Pane>().Any() ||
            sheet.GetFirstChild<Columns>()?.HasChildren != true || sheet.GetFirstChild<MergeCells>()?.HasChildren != true ||
            sheet.GetFirstChild<PageMargins>() is null ||
            sheet.GetFirstChild<PageSetup>() is not { PaperSize.Value: 9, Orientation.Value: var orientation, Id.Value: var printerId } ||
            orientation != OrientationValues.Portrait || printerId is null ||
            sheet.GetFirstChild<DocumentFormat.OpenXml.Spreadsheet.Drawing>()?.Id?.Value is not { } drawingId ||
            part.Parts.Count() != 2 || !part.TryGetPartById(printerId, out var printer) || printer is not SpreadsheetPrinterSettingsPart ||
            !part.TryGetPartById(drawingId, out var drawing) || drawing is not DrawingsPart draw ||
            draw.WorksheetDrawing?.ChildElements.ToArray() is not [Drawing.TwoCellAnchor anchor] ||
            !IsHeaderAnchorRow(anchor.FromMarker?.RowId) || !IsHeaderAnchorRow(anchor.ToMarker?.RowId) ||
            anchor.Elements<Drawing.Picture>().ToArray() is not [var picture] ||
            anchor.ChildElements.Any(element => element is not (Drawing.FromMarker or Drawing.ToMarker or Drawing.Picture or Drawing.ClientData)) ||
            picture.Descendants().Any(element => element.LocalName is "hlinkClick" or "hlinkHover") ||
            picture.BlipFill?.Blip?.Embed?.Value is not { } imageId || picture.BlipFill.Blip.Link is not null ||
            draw.Parts.Count() != 1 || !draw.TryGetPartById(imageId, out var image) ||
            image is not ImagePart || image.ContentType is not ("image/x-emf" or "image/emf"))
        {
            return false;
        }

        return sheet.GetFirstChild<Columns>()!.Elements<Column>().All(column => column.Max?.Value is <= 7 &&
            (column.Style is null || column.Style.Value < styleCount));
    }

    private static bool IsHeaderAnchorRow(Drawing.RowId? row) =>
        uint.TryParse(row?.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
        index < FirstRemovedRow - 1;

    private static bool ValidateCell(Cell cell, string address, SharedStringItem[] strings)
    {
        if (address == "G29")
        {
            return cell.CellFormula is { HasAttributes: false } sum && sum.Text == "SUM(G24:G28)" &&
                string.IsNullOrEmpty(cell.CellValue?.Text) && (cell.DataType is null || cell.DataType.Value == CellValues.Number);
        }
        if (cell.CellFormula is not null || cell.CellMetaIndex is not null || cell.ValueMetaIndex is not null)
        {
            return false;
        }
        if (NoncashCells.Contains(address))
        {
            return cell.InlineString is null && string.IsNullOrEmpty(cell.CellValue?.Text) &&
                (cell.DataType is null || cell.DataType.Value == CellValues.Number);
        }
        if (cell.DataType?.Value == CellValues.SharedString)
        {
            if (!int.TryParse(cell.CellValue?.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                index < 0 || index >= strings.Length)
            {
                return false;
            }
            cell.CellValue = null;
            cell.DataType = CellValues.InlineString;
            cell.InlineString = new InlineString(strings[index].ChildElements.Select(element => element.CloneNode(true)));
        }
        return cell.DataType is null || cell.DataType.Value == CellValues.Number || cell.DataType.Value == CellValues.InlineString;
    }

    private static bool HasPlaceholder(Dictionary<string, Cell> cells, string address, string token) =>
        cells.TryGetValue(address, out var cell) && cell.StyleIndex is not null &&
        cell.InlineString?.ChildElements.ToArray() is [Text text] &&
        text.Text.IndexOf(token, StringComparison.Ordinal) is var index && index >= 0 &&
        text.Text.LastIndexOf(token, StringComparison.Ordinal) == index;

    private static void SetText(Cell cell, string text)
    {
        cell.DataType = CellValues.InlineString;
        cell.InlineString!.GetFirstChild<Text>()!.Text = text;
    }

    private static void SetNumber(Cell cell, long amount)
    {
        cell.DataType = CellValues.Number;
        cell.CellValue = new CellValue((amount / 100m).ToString(CultureInfo.InvariantCulture));
    }
}

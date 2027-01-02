using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Spreadsheet;

namespace FuaPay.Web.Modules.Reporting.Infrastructure.Xlsx;

internal static class PrivateStatementStyles
{
    public static uint AppendReportStyles(Stylesheet template, Stylesheet report)
    {
        var fonts = template.Fonts ??= new Fonts();
        var fills = template.Fills ??= new Fills();
        var borders = template.Borders ??= new Borders();
        var bases = template.CellStyleFormats ??= new CellStyleFormats();
        var formats = template.CellFormats!;
        var numberFormats = template.NumberingFormats ??= new NumberingFormats();
        var fontOffset = (uint)fonts.ChildElements.Count;
        var fillOffset = (uint)fills.ChildElements.Count;
        var borderOffset = (uint)borders.ChildElements.Count;
        var baseOffset = (uint)bases.ChildElements.Count;
        var cellOffset = (uint)formats.ChildElements.Count;

        var nextNumber = numberFormats.Elements<NumberingFormat>().Select(item => item.NumberFormatId!.Value)
            .Append(163U).Max() + 1U;
        var numbers = new Dictionary<uint, uint>();
        foreach (var item in report.NumberingFormats!.Elements<NumberingFormat>())
        {
            var copy = (NumberingFormat)item.CloneNode(true);
            numbers.Add(item.NumberFormatId!.Value, nextNumber);
            copy.NumberFormatId = nextNumber++;
            numberFormats.Append(copy);
        }

        foreach (var item in report.Fonts!.Elements<Font>())
        {
            var copy = (Font)item.CloneNode(true);
            // The report's default font uses Calibri and dark1 from its original theme.
            copy.RemoveAllChildren<FontScheme>();
            if (copy.Color?.Theme is not null)
            {
                copy.Color.Theme = null;
                copy.Color.Rgb = "FF000000";
            }
            fonts.Append(copy);
        }
        fills.Append(report.Fills!.ChildElements.Select(item => item.CloneNode(true)));
        borders.Append(report.Borders!.ChildElements.Select(item => item.CloneNode(true)));
        bases.Append(report.CellStyleFormats!.Elements<CellFormat>().Select(Map));
        formats.Append(report.CellFormats!.Elements<CellFormat>().Select(Map));

        numberFormats.Count = Count(numberFormats);
        fonts.Count = Count(fonts);
        fills.Count = Count(fills);
        borders.Count = Count(borders);
        bases.Count = Count(bases);
        formats.Count = Count(formats);
        return cellOffset;

        CellFormat Map(CellFormat input)
        {
            var copy = (CellFormat)input.CloneNode(true);
            if (input.FontId is { } font)
            {
                copy.FontId = checked(font.Value + fontOffset);
            }
            if (input.FillId is { } fill)
            {
                copy.FillId = checked(fill.Value + fillOffset);
            }
            if (input.BorderId is { } border)
            {
                copy.BorderId = checked(border.Value + borderOffset);
            }
            if (input.FormatId is { } style)
            {
                copy.FormatId = checked(style.Value + baseOffset);
            }
            if (input.NumberFormatId is { } number && numbers.TryGetValue(number.Value, out var mapped))
            {
                copy.NumberFormatId = mapped;
            }
            return copy;
        }
    }

    private static uint Count(OpenXmlCompositeElement element) => (uint)element.ChildElements.Count;
}

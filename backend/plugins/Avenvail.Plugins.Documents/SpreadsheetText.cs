using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Avenvail.Plugins.Documents;

/// <summary>Reads an .xlsx workbook sheet by sheet: the sheet's name, then each row's values separated by tabs.</summary>
internal static partial class SpreadsheetText
{
    public static int Read(ZipArchive zip, Budget budget, TextBuilder output, CancellationToken ct)
    {
        var strings = SharedStrings(zip, budget);
        var sheets = Sheets(zip, budget);
        foreach (var (name, entry) in sheets)
        {
            ct.ThrowIfCancellationRequested();
            if (name is not null)
            {
                output.Append(name);
                output.Line();
            }
            ReadSheet(entry, budget, strings, output);
            output.Paragraph();
        }
        return sheets.Count;
    }

    private static List<string> SharedStrings(ZipArchive zip, Budget budget)
    {
        var strings = new List<string>();
        if (zip.GetEntry("xl/sharedStrings.xml") is not { } entry)
        {
            return strings;
        }
        using var reader = budget.Xml(entry);
        StringBuilder? current = null;
        var inText = false;
        while (reader.Read())
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Element when reader.LocalName == "si":
                    current = new StringBuilder();
                    if (reader.IsEmptyElement)
                    {
                        strings.Add("");
                        current = null;
                    }
                    break;
                case XmlNodeType.Element when reader.LocalName is "rPh" or "phoneticPr":
                    if (!reader.IsEmptyElement)
                    {
                        reader.Skip();
                        if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "si" && current is not null)
                        {
                            strings.Add(current.ToString());
                            current = null;
                        }
                    }
                    break;
                case XmlNodeType.Element when reader.LocalName == "t":
                    inText = !reader.IsEmptyElement;
                    break;
                case XmlNodeType.EndElement when reader.LocalName == "t":
                    inText = false;
                    break;
                case XmlNodeType.EndElement when reader.LocalName == "si" && current is not null:
                    strings.Add(current.ToString());
                    current = null;
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace when inText:
                    current?.Append(reader.Value);
                    break;
            }
        }
        return strings;
    }

    private static List<(string? Name, ZipArchiveEntry Entry)> Sheets(ZipArchive zip, Budget budget)
    {
        var targets = new Dictionary<string, string>();
        if (zip.GetEntry("xl/_rels/workbook.xml.rels") is { } rels)
        {
            using var reader = budget.Xml(rels);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Relationship"
                    && reader.GetAttribute("Id") is { } id && reader.GetAttribute("Target") is { } target)
                {
                    targets[id] = target.StartsWith('/') ? target[1..] : "xl/" + target;
                }
            }
        }
        var sheets = new List<(string?, ZipArchiveEntry)>();
        if (zip.GetEntry("xl/workbook.xml") is { } workbook)
        {
            using var reader = budget.Xml(workbook);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "sheet")
                {
                    var name = reader.GetAttribute("name");
                    var id = reader.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships");
                    if (id is not null && targets.TryGetValue(id, out var path) && zip.GetEntry(path) is { } entry)
                    {
                        sheets.Add((name, entry));
                    }
                }
            }
        }
        if (sheets.Count == 0)
        {
            sheets.AddRange(PackageText.Numbered(zip, SheetPattern()).Select(s => ((string?)null, s.Entry)));
        }
        return sheets;
    }

    private static void ReadSheet(ZipArchiveEntry entry, Budget budget, List<string> strings, TextBuilder output)
    {
        using var reader = budget.Xml(entry);
        string? type = null;
        var value = new StringBuilder();
        var inValue = false;
        var first = true;
        while (reader.Read())
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Element when reader.LocalName == "row":
                    first = true;
                    break;
                case XmlNodeType.Element when reader.LocalName == "c":
                    type = reader.GetAttribute("t");
                    value.Clear();
                    break;
                case XmlNodeType.Element when reader.LocalName is "v" or "t":
                    inValue = !reader.IsEmptyElement;
                    break;
                case XmlNodeType.Element when reader.LocalName == "f":
                    if (!reader.IsEmptyElement)
                    {
                        reader.Skip();
                        if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "v")
                        {
                            inValue = !reader.IsEmptyElement;
                        }
                    }
                    break;
                case XmlNodeType.EndElement when reader.LocalName is "v" or "t":
                    inValue = false;
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace when inValue:
                    value.Append(reader.Value);
                    break;
                case XmlNodeType.EndElement when reader.LocalName == "c":
                    var text = CellText(type, value.ToString(), strings);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        if (!first)
                        {
                            output.Append('\t');
                        }
                        output.Append(text);
                        first = false;
                    }
                    break;
                case XmlNodeType.EndElement when reader.LocalName == "row":
                    output.Line();
                    break;
            }
        }
    }

    private static string? CellText(string? type, string value, List<string> strings) => type switch
    {
        "s" => int.TryParse(value, out var index) && index >= 0 && index < strings.Count ? strings[index] : null,
        "b" => value == "1" ? "TRUE" : "FALSE",
        "e" => null,
        _ => value,
    };

    [GeneratedRegex(@"^xl/worksheets/sheet(\d{1,5})\.xml$")]
    private static partial Regex SheetPattern();
}

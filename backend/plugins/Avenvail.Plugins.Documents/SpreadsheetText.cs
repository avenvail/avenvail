using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Avenvail.Plugins.Documents;

/// <summary>Reads an .xlsx workbook sheet by sheet: the sheet's name, then each row's values separated by tabs.</summary>
internal static partial class SpreadsheetText
{
    public static void Read(ZipArchive zip, Budget budget, TextBuilder output)
    {
        var strings = SharedStrings(zip, budget);
        var sheets = Sheets(zip, budget);
        output.Pages = sheets.Count;
        foreach (var (name, entry) in sheets)
        {
            if (name is not null)
            {
                output.Append(name);
                output.Line();
            }
            ReadSheet(entry, budget, strings, output);
            output.Paragraph();
        }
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
        var read = true;
        while (!read || reader.Read())
        {
            read = true;
            budget.Tick();
            if (reader.EOF)
            {
                break;
            }
            switch (reader.NodeType)
            {
                case XmlNodeType.Element when reader.LocalName == "si":
                    if (reader.IsEmptyElement)
                    {
                        strings.Add("");
                    }
                    else
                    {
                        current = new StringBuilder();
                    }
                    break;
                case XmlNodeType.Element when reader.LocalName is "rPh" or "phoneticPr":
                    if (!reader.IsEmptyElement)
                    {
                        reader.Skip();
                        read = false;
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
        var sheets = new List<(string?, ZipArchiveEntry)>();
        if (zip.GetEntry("xl/workbook.xml") is { } workbook)
        {
            var relationships = PackageText.Relationships(zip, budget, workbook.FullName);
            using var reader = budget.Xml(workbook);
            while (reader.Read())
            {
                budget.Tick();
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "sheet"
                    && reader.GetAttribute("id", PackageText.RelationshipsNamespace) is { } id
                    && relationships.TryGetValue(id, out var target) && zip.GetEntry(target.Path) is { } entry)
                {
                    sheets.Add((reader.GetAttribute("name"), entry));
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
        var read = true;
        while (!read || reader.Read())
        {
            read = true;
            budget.Tick();
            if (reader.EOF)
            {
                break;
            }
            switch (reader.NodeType)
            {
                case XmlNodeType.Element when reader.LocalName == "row":
                    first = true;
                    break;
                case XmlNodeType.Element when reader.LocalName == "c":
                    type = reader.GetAttribute("t");
                    value.Clear();
                    if (reader.IsEmptyElement)
                    {
                        type = null;
                    }
                    break;
                case XmlNodeType.Element when reader.LocalName is "v" or "t":
                    inValue = !reader.IsEmptyElement;
                    break;
                case XmlNodeType.Element when reader.LocalName is "f" or "rPh":
                    if (!reader.IsEmptyElement)
                    {
                        reader.Skip();
                        read = false;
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
        "b" => value switch
        {
            "1" => "TRUE",
            "0" => "FALSE",
            _ => null,
        },
        "e" => null,
        _ => value,
    };

    [GeneratedRegex(@"^xl/worksheets/sheet(\d{1,5})\.xml$")]
    private static partial Regex SheetPattern();
}

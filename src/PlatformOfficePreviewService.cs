using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Audorix.Platform.Api.Storage;

public sealed record PlatformOfficePreviewResult(string? Text, bool TooLarge);

/// <summary>Extracts bounded, non-executable text from modern Open XML Office documents.</summary>
public static class PlatformOfficePreviewService
{
    public const long MaximumCompressedBytes = 10 * 1024 * 1024;
    private const long MaximumXmlBytes = 16 * 1024 * 1024;
    private const long MaximumXmlPartBytes = 8 * 1024 * 1024;
    private const int MaximumArchiveEntries = 2_048;
    private const int MaximumPreviewCharacters = 250_000;
    private const string WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string SheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string DrawingNamespace = "http://schemas.openxmlformats.org/drawingml/2006/main";

    public static bool IsSupported(string? contentType) => NormalizeMediaType(contentType) is
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" or
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" or
        "application/vnd.openxmlformats-officedocument.presentationml.presentation";

    public static async Task<PlatformOfficePreviewResult> ExtractTextAsync(Stream input, string? contentType, CancellationToken cancellationToken)
    {
        var archiveBytes = await ReadBoundedAsync(input, MaximumCompressedBytes, cancellationToken);
        if (archiveBytes is null) return new(null, TooLarge: true);

        try
        {
            using var archiveStream = new MemoryStream(archiveBytes, writable: false);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count > MaximumArchiveEntries) return new(null, TooLarge: true);
            var mediaType = NormalizeMediaType(contentType);
            var text = mediaType switch
            {
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document" =>
                    archive.GetEntry("word/document.xml") is { } document ? ExtractWord(document) : null,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" =>
                    archive.GetEntry("xl/workbook.xml") is not null ? ExtractWorkbook(archive) : null,
                "application/vnd.openxmlformats-officedocument.presentationml.presentation" =>
                    archive.GetEntry("ppt/presentation.xml") is not null ? ExtractPresentation(archive) : null,
                _ => null
            };
            return text is null ? new(null, TooLarge: false) : new(text, TooLarge: false);
        }
        catch (PreviewTooLargeException)
        {
            return new(null, TooLarge: true);
        }
        catch (InvalidDataException)
        {
            return new(null, TooLarge: false);
        }
        catch (XmlException)
        {
            return new(null, TooLarge: false);
        }
        catch (ArgumentException)
        {
            return new(null, TooLarge: false);
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream input, long maximumBytes, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) return output.ToArray();
            if (output.Length + read > maximumBytes) return null;
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static string? ExtractWord(ZipArchiveEntry documentEntry)
    {
        if (!TryLoadXml(documentEntry, out var document, out var tooLarge))
        {
            if (tooLarge) throw new PreviewTooLargeException();
            return null;
        }
        XNamespace word = WordNamespace;
        var output = new BoundedTextBuilder();
        foreach (var paragraph in document!.Descendants(word + "p"))
        {
            output.Append(string.Concat(paragraph.Descendants(word + "t").Select(node => node.Value)));
            output.AppendLine();
            if (output.IsFull) break;
        }
        return output.ToString();
    }

    private static string? ExtractPresentation(ZipArchive archive)
    {
        var slides = archive.Entries
            .Select(entry => (Entry: entry, Match: System.Text.RegularExpressions.Regex.Match(entry.FullName, @"^ppt/slides/slide(\d+)\.xml$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)))
            .Where(item => item.Match.Success && int.TryParse(item.Match.Groups[1].Value, out _))
            .OrderBy(item => int.Parse(item.Match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        if (slides.Length == 0) return null;
        if (!AreXmlPartsWithinLimit(slides.Select(item => item.Entry))) throw new PreviewTooLargeException();
        XNamespace drawing = DrawingNamespace;
        var output = new BoundedTextBuilder();
        for (var index = 0; index < slides.Length; index++)
        {
            if (!TryLoadXml(slides[index].Entry, out var slide, out var tooLarge))
            {
                if (tooLarge) throw new PreviewTooLargeException();
                return null;
            }
            output.AppendLine($"Slide {index + 1}");
            foreach (var paragraph in slide!.Descendants(drawing + "p"))
            {
                output.Append(string.Join(" ", paragraph.Descendants(drawing + "t").Select(node => node.Value)));
                output.AppendLine();
                if (output.IsFull) break;
            }
            output.AppendLine();
            if (output.IsFull) break;
        }
        return output.ToString();
    }

    private static string? ExtractWorkbook(ZipArchive archive)
    {
        var sheets = archive.Entries
            .Select(entry => (Entry: entry, Match: System.Text.RegularExpressions.Regex.Match(entry.FullName, @"^xl/worksheets/sheet(\d+)\.xml$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)))
            .Where(item => item.Match.Success && int.TryParse(item.Match.Groups[1].Value, out _))
            .OrderBy(item => int.Parse(item.Match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        if (sheets.Length == 0) return null;

        var xmlEntries = sheets.Select(item => item.Entry).ToList();
        var sharedStringsEntry = archive.GetEntry("xl/sharedStrings.xml");
        if (sharedStringsEntry is not null) xmlEntries.Add(sharedStringsEntry);
        if (!AreXmlPartsWithinLimit(xmlEntries)) throw new PreviewTooLargeException();

        var sharedStrings = new List<string>();
        if (sharedStringsEntry is not null)
        {
            if (!TryLoadXml(sharedStringsEntry, out var sharedDocument, out var tooLarge))
            {
                if (tooLarge) throw new PreviewTooLargeException();
                return null;
            }
            XNamespace sheet = SheetNamespace;
            sharedStrings.AddRange(sharedDocument!.Root?.Elements(sheet + "si")
                .Select(item => string.Concat(item.Descendants(sheet + "t").Select(node => node.Value))) ?? []);
        }

        XNamespace spreadsheet = SheetNamespace;
        var output = new BoundedTextBuilder();
        for (var index = 0; index < sheets.Length; index++)
        {
            if (!TryLoadXml(sheets[index].Entry, out var sheetDocument, out var tooLarge))
            {
                if (tooLarge) throw new PreviewTooLargeException();
                return null;
            }
            output.AppendLine($"Sheet {index + 1}");
            foreach (var row in sheetDocument!.Descendants(spreadsheet + "row"))
            {
                var cells = new List<string>();
                foreach (var cell in row.Elements(spreadsheet + "c"))
                {
                    var value = cell.Elements(spreadsheet + "v").FirstOrDefault()?.Value ??
                                string.Concat(cell.Descendants(spreadsheet + "is").Descendants(spreadsheet + "t").Select(node => node.Value));
                    if (cell.Attribute("t")?.Value == "s" && int.TryParse(value, out var sharedIndex))
                        value = sharedIndex >= 0 && sharedIndex < sharedStrings.Count ? sharedStrings[sharedIndex] : string.Empty;
                    var address = cell.Attribute("r")?.Value;
                    if (!string.IsNullOrEmpty(value)) cells.Add(string.IsNullOrEmpty(address) ? value : $"{address}: {value}");
                }
                if (cells.Count > 0) output.AppendLine(string.Join("\t", cells));
                if (output.IsFull) break;
            }
            output.AppendLine();
            if (output.IsFull) break;
        }
        return output.ToString();
    }

    private static bool AreXmlPartsWithinLimit(IEnumerable<ZipArchiveEntry> entries)
    {
        long total = 0;
        foreach (var entry in entries)
        {
            if (entry.Length > MaximumXmlPartBytes) return false;
            total += entry.Length;
            if (total > MaximumXmlBytes) return false;
        }
        return true;
    }

    private static bool TryLoadXml(ZipArchiveEntry entry, out XDocument? document, out bool tooLarge)
    {
        document = null;
        tooLarge = entry.Length > MaximumXmlPartBytes;
        if (tooLarge) return false;
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumXmlPartBytes,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true
        };
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, settings);
        document = XDocument.Load(reader, LoadOptions.None);
        return true;
    }

    private static string? NormalizeMediaType(string? contentType) => string.IsNullOrWhiteSpace(contentType)
        ? null
        : contentType.Split(';', 2)[0].Trim().ToLowerInvariant();

    private sealed class PreviewTooLargeException : Exception { }

    private sealed class BoundedTextBuilder
    {
        private readonly StringBuilder _builder = new();
        public bool IsFull => _builder.Length >= MaximumPreviewCharacters;

        public void Append(string value)
        {
            var remaining = MaximumPreviewCharacters - _builder.Length;
            if (remaining > 0) _builder.Append(value.AsSpan(0, Math.Min(value.Length, remaining)));
        }

        public void AppendLine(string value = "")
        {
            Append(value);
            if (!IsFull) _builder.AppendLine();
        }

        public override string ToString() => _builder.ToString();
    }
}

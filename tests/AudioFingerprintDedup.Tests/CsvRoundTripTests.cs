using System.Globalization;
using System.Text;

namespace AudioFingerprintDedup.Tests;

// Formula-injection decision: the indexer normalises every path with Path.GetFullPath, so report
// paths are always absolute ("/..." or "C:\..."). A value can therefore never start with '=', '+',
// '-' or '@', and Escape deliberately does not prefix or alter such names. These tests pin that:
// the bytes written for such names are exactly the path, quoted only when RFC 4180 requires it.
public sealed class CsvRoundTripTests
{
    private const string Header = "group,file_a,file_b,confidence,offset_seconds";

    private static readonly string[] Fragments =
    [
        "a", "Z", "0", " ", "  ", ",", ",,", "\"", "\"\"", "\n", "\r", "\r\n", "\t",
        "=", "+", "-", "@", "'", ";", "|", "é", "Ё", "日本", "音楽", "😀", "🎵", "\u00A0",
        "..", "\\", "%", "#", "&", "<>",
    ];

    [Fact]
    public void ToCsv_RandomPaths_RoundTripThroughIndependentParser()
    {
        var rnd = new Random(20261211);
        var pairs = new List<DuplicatePair>();
        var groups = new List<DuplicateGroup>();
        for (var i = 0; i < 300; i++)
        {
            var a = RandomPath(rnd, i, "a");
            var b = RandomPath(rnd, i, "b");
            var confidence = Math.Round(rnd.NextDouble(), 4);
            var offset = Math.Round(rnd.NextDouble() * 200 - 100, 3);
            pairs.Add(new DuplicatePair(a, b, confidence, offset));
            groups.Add(new DuplicateGroup([a, b], confidence));
        }

        var report = new DuplicateReport(0.8, 600, pairs, groups);
        var rows = ParseCsv(report.ToCsv());

        Assert.Equal(Header, string.Join(',', rows[0]));
        Assert.Equal(pairs.Count + 1, rows.Count);
        for (var i = 0; i < pairs.Count; i++)
        {
            var row = rows[i + 1];
            Assert.Equal(5, row.Count);
            var p = pairs[i];
            Assert.Equal(
                new[]
                {
                    (i + 1).ToString(CultureInfo.InvariantCulture),
                    p.PathA,
                    p.PathB,
                    p.Confidence.ToString("0.####", CultureInfo.InvariantCulture),
                    p.OffsetSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                },
                row);
        }

        Assert.All(rows, r => Assert.Equal(5, r.Count));
    }

    [Fact]
    public void ToCsv_PathWithEmbeddedNewline_StaysOneLogicalRow()
    {
        var report = new DuplicateReport(
            0.8,
            2,
            [new DuplicatePair("/lib/line one\nline two.wav", "/lib/cr\rhere.wav", 0.9, 0)],
            [new DuplicateGroup(["/lib/line one\nline two.wav", "/lib/cr\rhere.wav"], 0.9)]);

        var rows = ParseCsv(report.ToCsv());

        Assert.Equal(2, rows.Count);
        Assert.Equal("/lib/line one\nline two.wav", rows[1][1]);
        Assert.Equal("/lib/cr\rhere.wav", rows[1][2]);
    }

    [Fact]
    public void ToCsv_UnicodePaths_PreservedExactly()
    {
        var a = "/music/Ägypten/日本語/😀 emoji 🎵.wav";
        var b = "/музыка/Ёлка (live).flac";
        var c = "/音楽/東京 - 夜.mp3";
        var report = new DuplicateReport(
            0.8,
            3,
            [new DuplicatePair(a, b, 0.85, 0.5), new DuplicatePair(a, c, 0.81, 0)],
            [new DuplicateGroup([a, b, c], 0.85)]);

        var csv = report.ToCsv();
        var rows = ParseCsv(csv);

        Assert.Equal(a, rows[1][1]);
        Assert.Equal(b, rows[1][2]);
        Assert.Equal(c, rows[2][2]);
        Assert.Contains(a, csv, StringComparison.Ordinal);
    }

    [Fact]
    public void ToCsv_FormulaLookingNames_UnderAbsoluteRoot_AreNotAltered()
    {
        var a = "/lib/=SUM(A1)+1-@cmd.wav";
        var b = "/lib/+1-2.wav";
        var report = new DuplicateReport(
            0.8,
            2,
            [new DuplicatePair(a, b, 0.9, 0)],
            [new DuplicateGroup([a, b], 0.9)]);

        var csv = report.ToCsv();
        var rows = ParseCsv(csv);

        Assert.Equal(a, rows[1][1]);
        Assert.Equal(b, rows[1][2]);
        Assert.Equal("1,/lib/=SUM(A1)+1-@cmd.wav,/lib/+1-2.wav,0.9,0", csv.Split('\n')[1]);
    }

    [Fact]
    public void ToCsv_VeryLongPath_RoundTrips()
    {
        var sb = new StringBuilder("/lib/");
        while (sb.Length < 4000)
        {
            sb.Append("seg,\"x\" ");
        }

        var a = sb.ToString(0, 4000);
        var b = "/lib/" + new string('y', 4000) + ".wav";
        var report = new DuplicateReport(
            0.8,
            2,
            [new DuplicatePair(a, b, 0.9, 0)],
            [new DuplicateGroup([a, b], 0.9)]);

        var rows = ParseCsv(report.ToCsv());

        Assert.Equal(a, rows[1][1]);
        Assert.Equal(b, rows[1][2]);
        Assert.Equal(5, rows[1].Count);
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("ru-RU")]
    public void ToCsv_Confidence_IsInvariantCulture(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            var report = new DuplicateReport(
                0.8,
                2,
                [new DuplicatePair("/a.wav", "/b.wav", 0.9876, -1.5)],
                [new DuplicateGroup(["/a.wav", "/b.wav"], 0.9876)]);

            var rows = ParseCsv(report.ToCsv());

            Assert.Equal("0.9876", rows[1][3]);
            Assert.Equal("-1.5", rows[1][4]);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void ToCsv_EmptyReport_IsHeaderOnly()
    {
        var report = new DuplicateReport(0.8, 0, [], []);

        Assert.Equal(Header + "\n", report.ToCsv());
    }

    private static string RandomPath(Random rnd, int index, string side)
    {
        var sb = new StringBuilder("/lib/");
        var count = rnd.Next(1, 7);
        for (var i = 0; i < count; i++)
        {
            sb.Append(Fragments[rnd.Next(Fragments.Length)]);
        }

        // Unique suffix keeps every path distinct, so group numbering in the report is unambiguous.
        return sb.Append('-').Append(side).Append(index.ToString(CultureInfo.InvariantCulture)).Append(".wav").ToString();
    }

    // Independent RFC 4180 reader: quoted fields, doubled quotes, newlines inside quotes, CRLF or LF row ends.
    private static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var quotedField = false;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i += 2;
                        continue;
                    }

                    inQuotes = false;
                }
                else
                {
                    field.Append(c);
                }

                i++;
                continue;
            }

            switch (c)
            {
                case '"':
                    if (field.Length > 0 || quotedField)
                    {
                        throw new FormatException($"Unexpected quote at {i}.");
                    }

                    inQuotes = true;
                    quotedField = true;
                    i++;
                    break;
                case ',':
                    row.Add(field.ToString());
                    field.Clear();
                    quotedField = false;
                    i++;
                    break;
                case '\r' when i + 1 < text.Length && text[i + 1] == '\n':
                case '\n':
                    row.Add(field.ToString());
                    rows.Add(row);
                    row = [];
                    field.Clear();
                    quotedField = false;
                    i += c == '\r' ? 2 : 1;
                    break;
                default:
                    if (quotedField)
                    {
                        throw new FormatException($"Data after closing quote at {i}.");
                    }

                    field.Append(c);
                    i++;
                    break;
            }
        }

        if (inQuotes)
        {
            throw new FormatException("Unterminated quoted field.");
        }

        if (row.Count > 0 || field.Length > 0 || quotedField)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }

        return rows;
    }
}

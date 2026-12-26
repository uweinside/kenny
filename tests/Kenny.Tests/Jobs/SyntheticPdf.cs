using System.Globalization;
using System.Text;

namespace Kenny.Tests.Jobs;

static class SyntheticPdf
{
    public static byte[] Text(params string[] pages)
    {
        var objects = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            Encoding.ASCII.GetBytes($"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(0, pages.Length).Select(i => $"{3 + i * 2} 0 R"))}] /Count {pages.Length} >>"),
        };
        var font = 3 + pages.Length * 2;
        for (var index = 0; index < pages.Length; index++)
        {
            var page = 3 + index * 2;
            var content = page + 1;
            objects.Add(Encoding.ASCII.GetBytes(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {content} 0 R >>"));
            var stream = $"BT /F1 12 Tf 72 760 Td ({Escape(pages[index])}) Tj ET";
            objects.Add(Encoding.ASCII.GetBytes($"<< /Length {stream.Length} >>\nstream\n{stream}\nendstream"));
        }
        objects.Add(Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
        return Write(objects);
    }

    static byte[] Write(List<byte[]> objects)
    {
        using var pdf = new MemoryStream();
        Write(pdf, "%PDF-1.7\n");
        var offsets = new List<int> { 0 };
        for (var index = 0; index < objects.Count; index++)
        {
            offsets.Add(checked((int)pdf.Length));
            Write(pdf, $"{index + 1} 0 obj\n");
            pdf.Write(objects[index]);
            Write(pdf, "\nendobj\n");
        }
        var xref = checked((int)pdf.Length);
        Write(pdf, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1))
            Write(pdf, $"{offset.ToString("D10", CultureInfo.InvariantCulture)} 00000 n \n");
        Write(pdf, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }

    static void Write(Stream stream, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        stream.Write(bytes);
    }

    static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("(", "\\(", StringComparison.Ordinal).Replace(")", "\\)", StringComparison.Ordinal);
}

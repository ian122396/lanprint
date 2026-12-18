using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Text;

static class TextPrinting
{
    public const int MaxCharacters = 40000;
    const int MaxPages = 100;
    const int Width = 1654;
    const int Height = 2339;
    const int Margin = 135;
    const int LineHeight = 43;
    const int LinesPerPage = (Height - 2 * Margin) / LineHeight;

    public static void CreatePdf(string source, string destination)
    {
        string text = File.ReadAllText(source, Encoding.UTF8).Replace("\r\n", "\n").Replace('\r', '\n');
        using (var measure = new Bitmap(1, 1))
        using (var graphics = Graphics.FromImage(measure))
        using (var font = new Font("Microsoft YaHei", 31, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var format = new StringFormat(StringFormat.GenericTypographic)) {
            format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
            var lines = Layout(text, graphics, font, format);
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                WritePdf(output, lines, font, format);
        }
    }

    static List<string> Layout(string text, Graphics graphics, Font font, StringFormat format)
    {
        var lines = new List<string>();
        foreach (string raw in text.Split('\n')) {
            var expanded = new StringBuilder(raw.Length);
            foreach (char ch in raw) {
                if (ch == '\t') expanded.Append(' ', 4 - expanded.Length % 4);
                else if (!char.IsControl(ch)) expanded.Append(ch);
            }
            string line = expanded.ToString();
            int[] starts = StringInfo.ParseCombiningCharacters(line);
            if (starts.Length == 0) AddLine(lines, "");
            int first = 0;
            while (first < starts.Length) {
                int low = 1, high = Math.Min(starts.Length - first, 256);
                while (low < high) {
                    int middle = (low + high + 1) / 2;
                    string part = Slice(line, starts, first, middle);
                    if (graphics.MeasureString(part, font, PointF.Empty, format).Width <= Width - 2 * Margin)
                        low = middle;
                    else high = middle - 1;
                }
                AddLine(lines, Slice(line, starts, first, low));
                first += low;
            }
        }
        return lines;
    }

    static void AddLine(List<string> lines, string line)
    {
        if (lines.Count >= MaxPages * LinesPerPage) throw new ArgumentException("粘贴文本排版后最多 100 页。");
        lines.Add(line);
    }

    static string Slice(string line, int[] starts, int first, int count)
    {
        int end = first + count == starts.Length ? line.Length : starts[first + count];
        return line.Substring(starts[first], end - starts[first]);
    }

    static byte[] RenderPage(List<string> lines, int first, Font font, StringFormat format)
    {
        using (var page = new Bitmap(Width, Height, PixelFormat.Format24bppRgb))
        using (var graphics = Graphics.FromImage(page))
        using (var image = new MemoryStream()) {
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int row = 0; row < LinesPerPage && first + row < lines.Count; row++)
                graphics.DrawString(lines[first + row], font, Brushes.Black, new PointF(Margin, Margin + row * LineHeight), format);
            page.Save(image, ImageFormat.Jpeg);
            return image.ToArray();
        }
    }

    // Each A4 page uses a JPEG XObject so existing PDF preview and print consume the same layout.
    static void WritePdf(Stream output, List<string> lines, Font font, StringFormat format)
    {
        int pages = (lines.Count + LinesPerPage - 1) / LinesPerPage;
        ImagePdf.WritePages(output, pages, 595.276, 841.890, Width, Height, 0,
            i => RenderPage(lines, i * LinesPerPage, font, format));
    }
}

static class ImagePdf
{
    public static void WritePhoto(Stream output, Bitmap photo, string paper)
    {
        double w = 595.276, h = 841.890;
        switch (paper) {
            case "A3": w = 841.890; h = 1190.551; break;
            case "A5": w = 419.528; h = 595.276; break;
            case "Letter": w = 612; h = 792; break;
            case "Legal": w = 612; h = 1008; break;
        }
        if (photo.Width > photo.Height) { double swap = w; w = h; h = swap; }
        using (var jpeg = new MemoryStream())
        using (var parameters = new EncoderParameters(1)) {
            parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 95L);
            var encoder = Array.Find(ImageCodecInfo.GetImageEncoders(), c => c.FormatID == ImageFormat.Jpeg.Guid);
            photo.Save(jpeg, encoder, parameters);
            WritePages(output, 1, w, h, photo.Width, photo.Height, 18, i => jpeg.ToArray());
        }
    }

    public static void WritePages(Stream output, int pages, double w, double h, int width, int height,
        double margin, Func<int, byte[]> render)
    {
        double scale = Math.Min((w - 2 * margin) / width, (h - 2 * margin) / height);
        double dw = margin == 0 ? w : width * scale, dh = margin == 0 ? h : height * scale;
        var draw = Encoding.ASCII.GetBytes(Format("q {0:0.###} 0 0 {1:0.###} {2:0.###} {3:0.###} cm /PageImage Do Q\n",
            dw, dh, (w - dw) / 2, (h - dh) / 2));
        var offsets = new long[3 + pages * 3];
        Write(output, "%PDF-1.4\n");
        Object(output, offsets, 1, "<< /Type /Catalog /Pages 2 0 R >>");
        var kids = new StringBuilder();
        for (int i = 0; i < pages; i++) kids.Append((3 + i * 3).ToString(CultureInfo.InvariantCulture)).Append(" 0 R ");
        Object(output, offsets, 2, Format("<< /Type /Pages /Count {0} /Kids [{1}] >>", pages, kids));
        for (int i = 0; i < pages; i++) {
            int page = 3 + i * 3;
            Object(output, offsets, page, Format("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {2} {3}] /Resources << /XObject << /PageImage {0} 0 R >> >> /Contents {1} 0 R >>", page + 1, page + 2, w, h));
            var jpeg = render(i);
            StreamObject(output, offsets, page + 1, Format("/Type /XObject /Subtype /Image /Width {0} /Height {1} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode ", width, height), jpeg);
            StreamObject(output, offsets, page + 2, "", draw);
        }
        long xref = output.Position;
        Write(output, Format("xref\n0 {0}\n0000000000 65535 f \n", offsets.Length));
        for (int i = 1; i < offsets.Length; i++) Write(output, Format("{0:0000000000} 00000 n \n", offsets[i]));
        Write(output, Format("trailer\n<< /Size {0} /Root 1 0 R >>\nstartxref\n{1}\n%%EOF\n", offsets.Length, xref));
    }

    static string Format(string format, params object[] args)
    {
        return string.Format(CultureInfo.InvariantCulture, format, args);
    }

    static void Object(Stream output, long[] offsets, int number, string content)
    {
        offsets[number] = output.Position;
        Write(output, Format("{0} 0 obj\n{1}\nendobj\n", number, content));
    }

    static void StreamObject(Stream output, long[] offsets, int number, string fields, byte[] data)
    {
        offsets[number] = output.Position;
        Write(output, Format("{0} 0 obj\n<< {1}/Length {2} >>\nstream\n", number, fields, data.Length));
        output.Write(data, 0, data.Length);
        Write(output, "\nendstream\nendobj\n");
    }

    static void Write(Stream output, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        output.Write(bytes, 0, bytes.Length);
    }
}

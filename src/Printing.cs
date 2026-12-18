using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

sealed class Printable : IDisposable
{
    readonly PdfDocument pdf;
    readonly IRandomAccessStream pdfStream;
    readonly Image image;
    readonly Stream stream;
    public readonly int Count;

    public Printable(string path, string type)
    {
        if (type == "pdf") {
            stream = File.OpenRead(path);
            try {
                pdfStream = stream.AsRandomAccessStream();
                pdf = PdfDocument.LoadFromStreamAsync(pdfStream).AsTask().GetAwaiter().GetResult();
                Count = checked((int)pdf.PageCount);
                if (pdf.IsPasswordProtected || Count < 1 || Count > 500)
                    throw new ArgumentException("只支持未加密且不超过 500 页的 PDF。");
            } catch {
                Dispose();
                throw;
            }
        } else {
            stream = File.OpenRead(path);
            try {
                image = Image.FromStream(stream, true, false);
                Guid expected = type == "png" ? ImageFormat.Png.Guid : ImageFormat.Jpeg.Guid;
                if (image.RawFormat.Guid != expected || image.Width < 1 || image.Height < 1 ||
                    (long)image.Width * image.Height > 40000000)
                    throw new ArgumentException("图片格式不符或像素过多。");
                ApplyExifOrientation(image);
                Count = 1;
            } catch {
                Dispose();
                throw;
            }
        }
    }

    static void ApplyExifOrientation(Image img)
    {
        if (!img.PropertyIdList.Contains(274)) return;
        var value = img.GetPropertyItem(274).Value;
        if (value.Length == 0) return;
        switch (value[0]) {
            case 2: img.RotateFlip(RotateFlipType.RotateNoneFlipX); break;
            case 3: img.RotateFlip(RotateFlipType.Rotate180FlipNone); break;
            case 4: img.RotateFlip(RotateFlipType.Rotate180FlipX); break;
            case 5: img.RotateFlip(RotateFlipType.Rotate90FlipX); break;
            case 6: img.RotateFlip(RotateFlipType.Rotate90FlipNone); break;
            case 7: img.RotateFlip(RotateFlipType.Rotate270FlipX); break;
            case 8: img.RotateFlip(RotateFlipType.Rotate270FlipNone); break;
        }
    }

    public Bitmap Render(int number, int size)
    {
        if (image != null) {
            var ratio = Math.Min(1.0, (double)size / Math.Max(image.Width, image.Height));
            var bmp = new Bitmap(Math.Max(1, (int)(image.Width * ratio)), Math.Max(1, (int)(image.Height * ratio)));
            using (var g = Graphics.FromImage(bmp)) {
                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(image, new Rectangle(0, 0, bmp.Width, bmp.Height));
            }
            return bmp;
        }
        using (var page = pdf.GetPage((uint)(number - 1)))
        using (var rendered = new InMemoryRandomAccessStream()) {
            double ratio = size / Math.Max(page.Size.Width, page.Size.Height);
            var options = new PdfPageRenderOptions {
                DestinationWidth = (uint)Math.Max(1, Math.Round(page.Size.Width * ratio)),
                DestinationHeight = (uint)Math.Max(1, Math.Round(page.Size.Height * ratio))
            };
            page.RenderToStreamAsync(rendered, options).AsTask().GetAwaiter().GetResult();
            using (var input = rendered.GetInputStreamAt(0).AsStreamForRead())
            using (var bitmap = Image.FromStream(input))
                return new Bitmap(bitmap);
        }
    }
    public bool IsLandscape(int number)
    {
        if (image != null) return image.Width > image.Height;
        using (var page = pdf.GetPage((uint)(number - 1))) return page.Size.Width > page.Size.Height;
    }
    public void Dispose()
    {
        if (image != null) image.Dispose();
        if (pdfStream != null) pdfStream.Dispose();
        if (stream != null) stream.Dispose();
    }
}

static class Printing
{
    static readonly Dictionary<string, PaperKind> Sizes = new Dictionary<string, PaperKind> {
        {"A4", PaperKind.A4}, {"A3", PaperKind.A3}, {"A5", PaperKind.A5},
        {"Letter", PaperKind.Letter}, {"Legal", PaperKind.Legal}
    };

    public static string[] InstalledNames()
    {
        return PrinterSettings.InstalledPrinters.Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static int ProbeQueue(string name)
    {
        if (!IsQueueEligible(name)) return 0;
        Console.WriteLine(Data.Json(new Printer { name = name }));
        Console.Out.Flush();

        var settings = new PrinterSettings { PrinterName = name };
        if (!settings.IsValid) return 0;
        var papers = settings.PaperSizes.Cast<PaperSize>().ToArray();
        Console.WriteLine(Data.Json(new Printer {
            name = name, capabilitiesKnown = true, duplex = settings.CanDuplex, color = settings.SupportsColor,
            sizes = Sizes.Where(pair => papers.Any(paper => paper.Kind == pair.Value)).Select(pair => pair.Key).ToArray()
        }));
        return 0;
    }

    public static int MakeDefault(string name)
    {
#if TEST
        return 0;
#else
        if (string.IsNullOrWhiteSpace(name) || !IsQueueEligible(name) || !SetDefaultPrinter(name)) return 1;
        return string.Equals(new PrinterSettings().PrinterName, name, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
#endif
    }

    public static int Worker(string mode, string root, string id)
    {
        Data.Root = root;
        string report = Data.FileOf(id, ".result");
        var result = new Result { stage = "prepare" };
        try {
            Job job = Data.Read<Job>(Data.FileOf(id, ".request"));
            bool inspect = mode == "--inspect";
            bool office = Office.Supports(job.type);
            if (office && inspect) Office.ConvertToPdf(id, job.type);
            if (job.type == "text" && inspect) TextPrinting.CreatePdf(Data.FileOf(id, ".text"), DocumentPath(job));
            string format = IsPdf(job.type) ? "pdf" : job.type;
            using (var item = new Printable(DocumentPath(job), format)) {
                if (inspect) {
                    using (var preview = item.Render(1, 680)) preview.Save(PreviewPath(id, 1), ImageFormat.Jpeg);
                    result.count = item.Count;
                } else if (mode == "--photo-pdf") {
                    using (var bitmap = item.Render(1, 5000))
                    using (var output = File.Create(Data.FileOf(id, ".photo.pdf")))
                        ImagePdf.WritePhoto(output, bitmap, job.paper);
                } else {
#if TEST
                    foreach (int page in job.pages) using (item.Render(page, 680)) { }
                    result.spoolId = 812;
#else
                    Print(item, job, result, report);
#endif
                }
            }
            result.stage = "done";
            Data.Write(report, result);
            return 0;
        } catch (Exception e) {
            App.Log(e.GetType().Name + ": " + e.Message);
            result.error = mode == "--inspect"
                ? (e is ArgumentException ? e.Message : "文件无法解码。请检查文件是否损坏、加密或与扩展名不符。")
                : e.Message;
            Data.Write(report, result);
            return 1;
        }
    }

    public static string DocumentPath(Job job)
    {
        return Data.FileOf(job.id, "." + (IsPdf(job.type) ? "pdf" : job.type));
    }

    public static bool IsPdf(string type) { return type == "pdf" || type == "text" || Office.Supports(type); }

    public static string PreviewPath(string id, int page)
    {
        return Data.FileOf(id, page == 1 ? ".jpg-preview" : ".jpg-preview-" + page);
    }

    public static int RenderPreview(string id, int page)
    {
        string path = PreviewPath(id, page);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            if (File.Exists(path)) return 0;
            using (var item = new Printable(Data.FileOf(id, ".pdf"), "pdf"))
            using (var preview = item.Render(page, 680)) preview.Save(temp, ImageFormat.Jpeg);
            try { File.Move(temp, path); }
            catch (IOException) { if (!File.Exists(path)) throw; }
            return 0;
        } finally { Data.Delete(temp); }
    }

    static void Print(Printable item, Job job, Result result, string report)
    {
        if (!IsQueueEligible(job.printer)) throw new InvalidOperationException("指定的物理打印队列不可用。");
        var settings = new PrinterSettings { PrinterName = job.printer };
        if (!settings.IsValid) throw new InvalidOperationException("打印队列已移除或当前账户无权访问。");
        var pageSettings = settings.DefaultPageSettings;
        pageSettings.Landscape = item.IsLandscape(job.pages[0]);
        if (job.paper != "default") {
            var paper = settings.PaperSizes.Cast<PaperSize>().FirstOrDefault(p => p.Kind == Sizes[job.paper]);
            if (paper == null) throw new InvalidOperationException("驱动已经不支持选择的纸张。");
            pageSettings.PaperSize = paper;
        }
        if (job.color == "color" && !settings.SupportsColor) throw new InvalidOperationException("驱动已经不支持彩色。");
        if (job.color != "default") pageSettings.Color = job.color == "color";
        if (job.duplex != "default") {
            if (!settings.CanDuplex) throw new InvalidOperationException("驱动已经不支持双面设置。");
            settings.Duplex = job.duplex == "long" ? Duplex.Vertical :
                job.duplex == "short" ? Duplex.Horizontal : Duplex.Simplex;
        }
        settings.Copies = 1;

        IntPtr mode = settings.GetHdevmode(pageSettings);
        IntPtr locked = GlobalLock(mode);
        IntPtr dc = IntPtr.Zero;
        bool started = false;
        try {
            if (locked == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            dc = CreateDC("WINSPOOL", job.printer, null, locked);
            if (dc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            int width = GetDeviceCaps(dc, 8), height = GetDeviceCaps(dc, 10);
            int dpiX = GetDeviceCaps(dc, 88), dpiY = GetDeviceCaps(dc, 90);
            if (width < 1 || height < 1 || dpiX < 1 || dpiY < 1) throw new IOException("驱动没有提供可用的纸张尺寸。");
            int target = Math.Max(600, (int)Math.Min(5000, 300 * Math.Max((double)width / dpiX, (double)height / dpiY)));
            var doc = new DocInfo { Size = Marshal.SizeOf(typeof(DocInfo)), Name = Title(job.id) };
            using (var first = item.Render(job.pages[0], target)) {
                result.stage = "starting";
                Data.Write(report, result);
                int id = StartDoc(dc, ref doc);
                if (id <= 0) {
                    int error = Marshal.GetLastWin32Error();
                    result.stage = "prepare";
                    throw new Win32Exception(error, "Windows 打印队列拒绝了任务，错误代码 " + error + "。");
                }
                started = true;
                result.spoolId = id;
                result.stage = "started";
                Data.Write(report, result);
                for (int copy = 0; copy < job.copies; copy++) {
                    foreach (int number in job.pages) {
                        if (number == job.pages[0]) Draw(dc, first, width, height, dpiX, dpiY);
                        else using (var bitmap = item.Render(number, target)) Draw(dc, bitmap, width, height, dpiX, dpiY);
                    }
                    // Keep each copy on its own sheet when duplex may be enabled.
                    if (copy + 1 < job.copies && job.pages.Length % 2 == 1 &&
                        (job.duplex == "long" || job.duplex == "short" ||
                        (job.duplex == "default" && settings.CanDuplex && settings.Duplex != Duplex.Simplex))) {
                        Check(StartPage(dc));
                        Check(EndPage(dc));
                    }
                }
            }
            Check(EndDoc(dc));
            started = false;
        } finally {
            if (started) AbortDoc(dc);
            if (dc != IntPtr.Zero) DeleteDC(dc);
            if (locked != IntPtr.Zero) GlobalUnlock(mode);
            GlobalFree(mode);
        }
    }

    static void Draw(IntPtr dc, Bitmap bitmap, int width, int height, int dpiX, int dpiY)
    {
        Check(StartPage(dc));
        using (var g = Graphics.FromHdc(dc)) {
            g.PageUnit = GraphicsUnit.Pixel;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            double heightInches = Math.Min((double)height / dpiY, (double)width / dpiX * bitmap.Height / bitmap.Width);
            int drawH = (int)Math.Round(heightInches * dpiY);
            int drawW = (int)Math.Round(heightInches * bitmap.Width / bitmap.Height * dpiX);
            g.DrawImage(bitmap, new Rectangle((width - drawW) / 2, (height - drawH) / 2, drawW, drawH));
        }
        Check(EndPage(dc));
    }
    static void Check(int value) { if (value <= 0) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    static string Title(string id) { return "LanPrint-" + id; }

    static bool IsQueueEligible(string name)
    {
        IntPtr handle;
        if (!OpenPrinter(name, out handle, IntPtr.Zero)) return false;
        try {
            int size;
            GetPrinter(handle, 5, IntPtr.Zero, 0, out size);
            if (size < Marshal.SizeOf(typeof(PrinterInfo))) return false;
            var buffer = Marshal.AllocHGlobal(size);
            try {
                if (!GetPrinter(handle, 5, buffer, size, out size)) return false;
                var info = (PrinterInfo)Marshal.PtrToStructure(buffer, typeof(PrinterInfo));
                string ports = Marshal.PtrToStringUni(info.Port) ?? "";
                return ports.Length > 0 && ports.Split(',').All(port => {
                    var key = port.Trim().ToUpperInvariant();
                    return key != "FILE:" && key != "PORTPROMPT:" && key != "SHRFAX:" &&
                        !key.StartsWith("ONENOTE") && !key.StartsWith("NUL") && !key.EndsWith("\\*.PDF", StringComparison.Ordinal);
                });
            } finally { Marshal.FreeHGlobal(buffer); }
        } finally { ClosePrinter(handle); }
    }

    public static int FindInQueue(Job job)
    {
        IntPtr handle;
        if (!OpenPrinter(job.printer, out handle, IntPtr.Zero)) return 0;
        try {
            int size, returned;
            EnumJobs(handle, 0, 1000, 1, IntPtr.Zero, 0, out size, out returned);
            if (size <= 0 || size > 16000000) return 0;
            var buffer = Marshal.AllocHGlobal(size);
            try {
                if (!EnumJobs(handle, 0, 1000, 1, buffer, size, out size, out returned)) return 0;
                int step = Marshal.SizeOf(typeof(JobInfo));
                for (int i = 0; i < returned; i++) {
                    var info = (JobInfo)Marshal.PtrToStructure(IntPtr.Add(buffer, i * step), typeof(JobInfo));
                    if (Marshal.PtrToStringUni(info.Document) == Title(job.id)) return info.Id;
                }
                return 0;
            } finally { Marshal.FreeHGlobal(buffer); }
        } finally { ClosePrinter(handle); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DocInfo { public int Size; public string Name; public string Output; public string Type; public int Flags; }
    [StructLayout(LayoutKind.Sequential)]
    struct PrinterInfo { public IntPtr Name, Port; public int Attributes, DeviceTimeout, RetryTimeout; }
    [StructLayout(LayoutKind.Sequential)]
    struct JobInfo {
        public int Id;
        public IntPtr Printer, Machine, User, Document, DataType, StatusText;
        public int Status, Priority, Position, TotalPages, Printed;
        public short Year, Month, Weekday, Day, Hour, Minute, Second, Millisecond;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr h);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateDC(string driver, string device, string output, IntPtr mode);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern int StartDoc(IntPtr dc, ref DocInfo doc);
    [DllImport("gdi32.dll", SetLastError = true)] static extern int StartPage(IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] static extern int EndPage(IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] static extern int EndDoc(IntPtr dc);
    [DllImport("gdi32.dll")] static extern int AbortDoc(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr dc, int index);
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool OpenPrinter(string name, out IntPtr printer, IntPtr defaults);
    [DllImport("winspool.drv", CharSet = CharSet.Unicode)] static extern bool SetDefaultPrinter(string name);
    [DllImport("winspool.drv")] static extern bool ClosePrinter(IntPtr printer);
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetPrinter(IntPtr printer, int level, IntPtr buffer, int bytes, out int needed);
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool EnumJobs(IntPtr printer, int first, int count, int level, IntPtr buffer, int bytes, out int needed, out int returned);
}

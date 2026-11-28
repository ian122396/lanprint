using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

static class Office
{
    const long MaxExpandedBytes = 256L * 1024 * 1024;
    const long MaxPdfBytes = 100L * 1024 * 1024;
    public const int InspectTimeout = 80000;
    static readonly string Converter = Environment.GetEnvironmentVariable("LANPRINT_SOFFICE") ??
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LibreOffice", "program", "soffice.com");
    public static bool Available { get { return !string.IsNullOrEmpty(Converter) && Path.IsPathRooted(Converter) && File.Exists(Converter); } }

    public static bool Supports(string type) { return MainPart(type) != null; }
    static string MainPart(string type)
    {
        switch (type) {
            case "docx": return "word/document.xml";
            case "pptx": return "ppt/presentation.xml";
            case "xlsx": return "xl/workbook.xml";
            default: return null;
        }
    }

    public static void ConvertToPdf(string id, string type)
    {
        if (!Available) throw new ArgumentException("打印主机尚未启用 Office 文件转换。");
        string source = Data.FileOf(id, "." + type);
        CheckPackage(source, type);
        string work = Data.FileOf(id, ".office-work");
        string profile = Path.Combine(work, "profile");
        string user = Path.Combine(profile, "user");
        Directory.CreateDirectory(user);
        File.WriteAllText(Path.Combine(user, "registrymodifications.xcu"), ProfileSettings, new UTF8Encoding(false));

        // The worker owns this job for its lifetime, so its converter descendants also
        // terminate when the worker exits or the server kills it on timeout.
        ContainWorker();
        string arguments = "\"-env:UserInstallation=" + new Uri(profile).AbsoluteUri +
            "\" --headless --norestore --convert-to pdf --outdir \"" + work + "\" \"" + source + "\"";
        var info = new ProcessStartInfo(Converter, arguments) {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work
        };
        using (var process = Process.Start(info)) {
            if (!process.WaitForExit(65000)) throw new ArgumentException("Office 文件转换超时。");
            if (process.ExitCode != 0) throw new ArgumentException("无法转换 Office 文件。请检查文件是否损坏或加密。");
        }
        string pdf = Path.Combine(work, id + ".pdf");
        var output = new FileInfo(pdf);
        if (!output.Exists || output.Length == 0)
            throw new ArgumentException("无法转换 Office 文件。请检查文件是否损坏或加密。");
        if (output.Length > MaxPdfBytes) throw new ArgumentException("转换后的 PDF 超过 100 MB。");
        File.Move(pdf, Data.FileOf(id, ".pdf"));
    }

    static void CheckPackage(string path, string type)
    {
        try {
            using (var stream = File.OpenRead(path))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read)) {
                if (archive.GetEntry("[Content_Types].xml") == null || archive.GetEntry(MainPart(type)) == null)
                    throw new InvalidDataException();
                long remaining = MaxExpandedBytes;
                foreach (var entry in archive.Entries) {
                    if (entry.Length > remaining) throw new ArgumentException("Office 文件解压后超过 256 MB。");
                    remaining -= entry.Length;
                }
            }
        } catch (InvalidDataException) {
            throw new ArgumentException("Office 文件损坏、加密或与扩展名不符。");
        }
    }

    public static void Cleanup(string id)
    {
        string work = Data.FileOf(id, ".office-work");
        if (!work.StartsWith(@"\\?\", StringComparison.Ordinal))
            work = work.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + work.Substring(2) : @"\\?\" + work;
        try { Directory.Delete(work, true); }
        catch (DirectoryNotFoundException e) { if (Directory.Exists(work)) App.Log(e.Message); }
        catch (IOException e) { App.Log(e.Message); }
        catch (UnauthorizedAccessException e) { App.Log(e.Message); }
    }

    const string ProfileSettings = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<oor:items xmlns:oor=""http://openoffice.org/2001/registry"">
  <item oor:path=""/org.openoffice.Office.Common/Security/Scripting""><prop oor:name=""DisableMacrosExecution"" oor:op=""fuse""><value>true</value></prop></item>
  <item oor:path=""/org.openoffice.Office.Common/Security/Scripting""><prop oor:name=""MacroSecurityLevel"" oor:op=""fuse""><value>3</value></prop></item>
  <item oor:path=""/org.openoffice.Office.Common/Security/Scripting""><prop oor:name=""BlockUntrustedRefererLinks"" oor:op=""fuse""><value>true</value></prop></item>
  <item oor:path=""/org.openoffice.Office.Calc/Content/Update""><prop oor:name=""Link"" oor:op=""fuse""><value>1</value></prop></item>
  <item oor:path=""/org.openoffice.Office.Writer/Content/Update""><prop oor:name=""Link"" oor:op=""fuse""><value>2</value></prop></item>
</oor:items>";

    static void ContainWorker()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception();
        var limits = new JobLimits();
        limits.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(JobLimits))) &&
            AssignProcessToJobObject(job, GetCurrentProcess())) return;
        int error = Marshal.GetLastWin32Error();
        CloseHandle(job);
        throw new Win32Exception(error);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JobLimits info, int size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
}

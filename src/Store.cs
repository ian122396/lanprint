using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

static class Data
{
    public static string Root;
    public static string Jobs { get { return Path.Combine(Root, "files"); } }
    public static string FileOf(string id, string ext) { return Path.Combine(Jobs, id + ext); }

    public static string Json(object value) { return new JavaScriptSerializer().Serialize(value); }
    public static T Parse<T>(string value) { return new JavaScriptSerializer().Deserialize<T>(value); }
    public static T Read<T>(string path) { return Parse<T>(File.ReadAllText(path, Encoding.UTF8)); }

    public static void Write(string path, object value)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            var bytes = Encoding.UTF8.GetBytes(Json(value));
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        } finally { Delete(temp); }
    }
    public static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    public static long Now { get { return DateTimeOffset.UtcNow.ToUnixTimeSeconds(); } }
}

sealed class Config
{
    public string access;
    public string admin;
    public string signingKey;
    public bool paused;
    public string[] printers = new string[0];
    public Dictionary<string, IppPrinter> ippPrinters = new Dictionary<string, IppPrinter>();
    public AccessPolicy policy = new AccessPolicy();
    public int maxMB = 30;
}
sealed class SettingsUpdate
{
    public bool paused;
    public string[] printers;
    public int maxMB;
    public Dictionary<string, string> ippUris;
}
sealed class Job
{
    public string id;
    public string owner;
    public string name;
    public string type;
    public string printer;
    public string state;
    public string note;
    public string paper;
    public string color;
    public string duplex;
    public int count;
    public int copies;
    public int[] pages;
    public int spoolId;
    public string ippUri;
    public string ippUuid;
    public IppStatus ippStatus;
    public long ippChecked;
    public bool ippStatusUnavailable;
    public long created;
    public long updated;
}
sealed class Printer
{
    public string name;
    public bool capabilitiesKnown;
    public bool duplex;
    public bool color;
    public bool ippDirect;
    public bool pageRanges;
    public string[] sizes = new string[0];
}
sealed class Options
{
    public string printer;
    public string pages;
    public string paper;
    public string color;
    public string duplex;
    public int copies;
}
sealed class Result
{
    public int count;
    public int spoolId;
    public string error;
    public string stage;
}
sealed class Problem : Exception
{
    public readonly int Status;
    public Problem(int status, string message) : base(message) { Status = status; }
}

sealed class JobStore : IDisposable
{
    private IntPtr db;
    public JobStore(string path)
    {
        int rc = sqlite3_open_v2(Utf8(path), out db, 2 | 4, IntPtr.Zero);
        if (rc != 0) throw new IOException("SQLite open failed: " + rc);
        Run("PRAGMA journal_mode=WAL");
        Run("PRAGMA synchronous=FULL");
        Run("CREATE TABLE IF NOT EXISTS jobs (id TEXT PRIMARY KEY, state TEXT NOT NULL, created INTEGER NOT NULL, payload TEXT NOT NULL)");
    }
    public void Save(Job job)
    {
        Run("INSERT OR REPLACE INTO jobs VALUES (?, ?, ?, ?)", job.id, job.state,
            job.created.ToString(CultureInfo.InvariantCulture), Data.Json(job));
    }
    public Job Get(string id)
    {
        var rows = Run("SELECT payload FROM jobs WHERE id = ?", id);
        return rows.Count == 0 ? null : Data.Parse<Job>(rows[0]);
    }
    public List<Job> All()
    {
        return Run("SELECT payload FROM jobs ORDER BY created, rowid").ConvertAll(Data.Parse<Job>);
    }
    public void Remove(string id) { Run("DELETE FROM jobs WHERE id = ?", id); }
    private List<string> Run(string sql, params string[] args)
    {
        IntPtr statement;
        Check(sqlite3_prepare_v2(db, Utf8(sql), -1, out statement, IntPtr.Zero));
        try {
            for (int i = 0; i < args.Length; i++)
                Check(sqlite3_bind_text(statement, i + 1, Utf8(args[i]), -1, new IntPtr(-1)));
            var values = new List<string>();
            int step;
            while ((step = sqlite3_step(statement)) == 100) {
                var p = sqlite3_column_text(statement, 0);
                int length = sqlite3_column_bytes(statement, 0);
                if (p == IntPtr.Zero) continue;
                var bytes = new byte[length];
                Marshal.Copy(p, bytes, 0, length);
                values.Add(Encoding.UTF8.GetString(bytes));
            }
            if (step != 101) Check(step);
            return values;
        } finally { sqlite3_finalize(statement); }
    }
    private static byte[] Utf8(string text) { return Encoding.UTF8.GetBytes(text + "\0"); }
    private static void Check(int code) { if (code != 0) throw new IOException("SQLite error: " + code); }
    public void Dispose() { if (db != IntPtr.Zero) { sqlite3_close(db); db = IntPtr.Zero; } }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close(IntPtr db);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int bytes, out IntPtr stmt, IntPtr tail);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_text(IntPtr stmt, int col, byte[] text, int bytes, IntPtr free);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(IntPtr stmt);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_bytes(IntPtr stmt, int col);
}

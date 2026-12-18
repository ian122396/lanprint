using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

static class App
{
    static int Port = 8787;
    const int Hour = 3600;
    const int HistoryFileLifetime = 24 * Hour;
    const int PrinterProbeTimeout = 8000;
    static readonly Encoding Utf8 = new UTF8Encoding(false);
    static readonly object Gate = new object();
    static readonly object LogGate = new object();
    static readonly object DefaultPrinterGate = new object();
    static readonly Semaphore Clients = new Semaphore(24, 24);
    static readonly Semaphore Inspectors = new Semaphore(2, 2);
    static readonly HashSet<string> Busy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, int> Attempts = new Dictionary<string, int>();
    static int totalAttempts;
    static long loginWindow;
    static volatile Printer[] catalog = new Printer[0];
    static bool lan;
    static bool campus;
    static bool quiet;
    static Config config;
    static JobStore store;
    static string Settings { get { return Path.Combine(Data.Root, "settings.json"); } }

    public static int Main(string[] args)
    {
        // LibreOffice's per-document profile can contain paths longer than MAX_PATH.
        AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
        AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        Console.OutputEncoding = Utf8;
        try {
            if (args.Length == 2 && (args[0] == "--probe-printer" || args[0] == "--set-default-printer")) {
                quiet = true;
                // Also bound driver calls when the server exits before collecting this worker.
                var name = Utf8.GetString(Convert.FromBase64String(args[1]));
                using (var timeout = new Timer(delegate {
                    using (var current = Process.GetCurrentProcess()) current.Kill();
                }, null, PrinterProbeTimeout, Timeout.Infinite))
                    return args[0] == "--probe-printer" ? Printing.ProbeQueue(name) : Printing.MakeDefault(name);
            }
            if (args.Length == 3 && (args[0] == "--photo-pdf" || args[0] == "--inspect" || args[0] == "--print" || args[0] == "--find")) {
                quiet = true;
                Data.Root = Path.GetFullPath(args[1]);
                if (!Id(args[2])) return 2;
                if (args[0] == "--find") {
                    var job = Data.Read<Job>(Data.FileOf(args[2], ".request"));
                    Data.Write(Data.FileOf(job.id, ".lookup"), new Result { spoolId = Printing.FindInQueue(job) });
                    return 0;
                }
                return Printing.Worker(args[0], Data.Root, args[2]);
            }
            if (args.Length == 4 && args[0] == "--preview") {
                quiet = true;
                Data.Root = Path.GetFullPath(args[1]);
                int page;
                if (!Id(args[2]) || !int.TryParse(args[3], out page) || page < 2 || page > 500) return 2;
                return Printing.RenderPreview(args[2], page);
            }
            quiet = args.Contains("--quiet");
            lan = args.Contains("--lan");
            campus = lan && args.Contains("--campus");
            int portArg = Array.IndexOf(args, "--port");
            if (portArg >= 0 && (portArg + 1 >= args.Length ||
                !int.TryParse(args[portArg + 1], NumberStyles.None, CultureInfo.InvariantCulture, out Port) || Port < 1 || Port > 65535))
                throw new ArgumentException("--port 须为 1 至 65535。");
            int pos = Array.IndexOf(args, "--data");
            Data.Root = Path.GetFullPath(pos >= 0 && pos + 1 < args.Length ? args[pos + 1] :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanPrint"));
            Directory.CreateDirectory(Data.Root);
            if (args.Contains("--info")) {
                ShowInfo(Data.Read<Config>(Settings));
                return 0;
            }
            Directory.CreateDirectory(Data.Jobs);
            using (var held = new FileStream(Path.Combine(Data.Root, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) {
                config = File.Exists(Settings) ? Data.Read<Config>(Settings) :
                    new Config { access = RandomHex(5), admin = RandomHex(10), signingKey = RandomHex(32) };
                if (config.policy == null) config.policy = new AccessPolicy();
                if (config.ippPrinters == null) config.ippPrinters = new Dictionary<string, IppPrinter>();
                if (!File.Exists(Settings)) Data.Write(Settings, config);
                if (args.Contains("--init")) { ShowInfo(config); return 0; }
                if (!HttpListener.IsSupported) {
                    Log("Windows HTTP 服务（HTTP.sys）当前不可用，请在目标机上检查后重试。");
                    return 1;
                }
                using (store = new JobStore(Path.Combine(Data.Root, "queue.db")))
                using (var listener = new HttpListener()) {
                    listener.Prefixes.Add(lan ? "http://+:" + Port + "/" : "http://127.0.0.1:" + Port + "/");
                    listener.TimeoutManager.EntityBody = TimeSpan.FromSeconds(90);
                    try { listener.Start(); }
                    catch (HttpListenerException e) {
                        if (e.NativeErrorCode == 5) Log("启动监听时被拒绝访问。请右键启动脚本并选择「以管理员身份运行」。");
                        else Log("无法监听 TCP " + Port + "，请检查端口是否已被占用。");
                        throw;
                    }
                    Log("Listening on port " + Port + (lan ? " (LAN)" : " (loopback)"));
                    if (!quiet) ShowInfo(config);
                    StartThread(RefreshPrinters);
                    StartThread(Schedule);
                    while (true) {
                        var request = listener.GetContext();
                        if (!Clients.WaitOne(0)) {
                            request.Response.StatusCode = 503;
                            request.Response.Close();
                        } else ThreadPool.QueueUserWorkItem(delegate {
                            try { Serve(request); } finally { Clients.Release(); }
                        });
                    }
                }
            }
        } catch (Exception e) {
            Log(e.ToString());
            return 1;
        }
    }

    static void ShowInfo(Config settings)
    {
        Console.WriteLine("本机管理地址  http://127.0.0.1:" + Port + "/");
        foreach (var net in Interfaces()) Console.WriteLine("内网访问地址  http://" + net.Address + ":" + Port + "/");
        Console.WriteLine("普通打印码    " + settings.access);
        Console.WriteLine("管理员码      " + settings.admin);
    }
    public static void Log(string message)
    {
        string line = DateTime.Now.ToString("s") + "  " + message;
        if (!quiet) Console.Error.WriteLine(line);
        if (Data.Root == null) return;
        lock (LogGate) {
            try {
                string path = Path.Combine(Data.Root, "server.log");
                if (File.Exists(path) && new FileInfo(path).Length > 512000) {
                    Data.Delete(path + ".old");
                    File.Move(path, path + ".old");
                }
                using (var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                using (var writer = new StreamWriter(file, Utf8)) writer.WriteLine(line);
            } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
    static void StartThread(ThreadStart action) { new Thread(action) { IsBackground = true }.Start(); }

    static IEnumerable<UnicastIPAddressInformation> Interfaces()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces()) {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var address in adapter.GetIPProperties().UnicastAddresses)
                if (address.Address.AddressFamily == AddressFamily.InterNetwork && address.IPv4Mask != null)
                    yield return address;
        }
    }
    static IPAddress IPv4(IPAddress a) { return a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a; }
    static bool CanConnect(HttpListenerRequest request)
    {
        var ip = IPv4(request.RemoteEndPoint.Address);
        var local = IPv4(request.LocalEndPoint.Address);
        if (request.UserHostName == null ||
            !(request.UserHostName == local + ":" + Port ||
              (IPAddress.IsLoopback(ip) && request.UserHostName.Equals("localhost:" + Port, StringComparison.OrdinalIgnoreCase)))) return false;
        if (IPAddress.IsLoopback(ip)) return IPAddress.IsLoopback(local);
        if (!lan || ip.AddressFamily != AddressFamily.InterNetwork || local.AddressFamily != AddressFamily.InterNetwork) return false;
        var selected = Interfaces().FirstOrDefault(a => a.Address.Equals(local));
        if (selected == null) return false;
        var remoteBytes = ip.GetAddressBytes();
        var localBytes = local.GetAddressBytes();
        if (campus && localBytes[0] == 192 && localBytes[1] == 168 && remoteBytes[0] == 192 && remoteBytes[1] == 168)
            return true;
        var mask = selected.IPv4Mask.GetAddressBytes();
        if (mask.All(b => b == 0)) return false;
        for (int i = 0; i < 4; i++) if ((remoteBytes[i] & mask[i]) != (localBytes[i] & mask[i])) return false;
        return true;
    }

    sealed class Session
    {
        public string owner;
        public bool admin;
        public string stamp;
    }
    static string RandomHex(int length)
    {
        var bytes = new byte[length];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
        return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }
    static bool Id(string id)
    {
        return AccessPolicy.ValidId(id);
    }
    static bool Equal(string a, string b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        int difference = 0;
        for (int i = 0; i < a.Length; i++) difference |= a[i] ^ b[i];
        return difference == 0;
    }
    static string Sign(string value)
    {
        using (var hmac = new HMACSHA256(Utf8.GetBytes(config.signingKey)))
            return Convert.ToBase64String(hmac.ComputeHash(Utf8.GetBytes(value))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
    static Session Authenticate(HttpListenerRequest request)
    {
        var cookie = request.Cookies["lanprint"];
        if (cookie == null) return null;
        var parts = cookie.Value.Split('.');
        long expiry;
        if (parts.Length != 4 || !Id(parts[0]) || !long.TryParse(parts[2], out expiry) || expiry <= Data.Now) return null;
        string kind = parts[1];
        if (kind != "a" && kind != "p" && !(kind.Length == 33 && kind[0] == 'u' && Id(kind.Substring(1)))) return null;
        var session = new Session { owner = parts[0], admin = kind == "a", stamp = kind[0] == 'u' ? kind.Substring(1) : null };
        lock (Gate) {
            return Equal(parts[3], Sign(string.Join(".", parts.Take(3)))) && Active(session) ? session : null;
        }
    }
    // Called with Gate held.
    static bool Active(Session session)
    {
        if (session.stamp == null) return session.admin || config.policy.sharedCode;
        var account = config.policy.Find(session.owner);
        return account != null && account.enabled && account.stamp == session.stamp;
    }
    static int LoginAttempts(string remote)
    {
        if (Data.Now >= loginWindow) { Attempts.Clear(); totalAttempts = 0; loginWindow = Data.Now + 300; }
        int attempts;
        Attempts.TryGetValue(remote, out attempts);
        if (attempts >= 12 || totalAttempts >= 100) throw new Problem(429, "尝试次数过多，请稍后再试。");
        return attempts;
    }
    static void SignIn(HttpListenerContext context)
    {
        var code = ReadBody<Dictionary<string, string>>(context.Request, 2048);
        string supplied;
        if (code == null || !code.TryGetValue("code", out supplied) || string.IsNullOrEmpty(supplied) || supplied.Length > 128)
            throw new Problem(400, "请输入访问码。");
        string name;
        code.TryGetValue("username", out name);
        name = (name ?? "").Trim();
        if (name.Length > 32) throw new Problem(400, "账号名过长。");
        string remote = context.Request.RemoteEndPoint.Address.ToString();
        PrintAccount account = null;
        lock (Gate) {
            LoginAttempts(remote);
            if (name.Length > 0) account = config.policy.users.FirstOrDefault(user => user.name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        bool verified = name.Length > 0 && AccessPolicy.CheckCode(account, supplied);
        bool admin = false;
        string cookie;
        lock (Gate) {
            int count = LoginAttempts(remote);
            string legacy = supplied.Trim().ToLowerInvariant();
            admin = name.Length == 0 && Equal(legacy, config.admin);
            bool allowed = name.Length > 0
                ? verified && object.ReferenceEquals(account, config.policy.Find(account.id))
                : admin || (config.policy.sharedCode && Equal(legacy, config.access));
            if (!allowed) {
                Attempts[remote] = count + 1;
                totalAttempts++;
                throw new Problem(401, "账号或访问码不正确。");
            }
            var existing = name.Length == 0 ? Authenticate(context.Request) : null;
            string owner = name.Length > 0 ? account.id : existing != null && existing.stamp == null ? existing.owner : RandomHex(16);
            string kind = name.Length > 0 ? "u" + account.stamp : admin ? "a" : "p";
            string value = owner + "." + kind + "." + (Data.Now + 24 * Hour);
            cookie = value + "." + Sign(value);
        }
        context.Response.AppendHeader("Set-Cookie", "lanprint=" + cookie + "; Path=/; HttpOnly; SameSite=Strict; Max-Age=86400");
        Send(context, new { admin = admin });
    }

    static void Serve(HttpListenerContext c)
    {
        var request = c.Request;
        var response = c.Response;
        try {
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["X-Frame-Options"] = "DENY";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["Content-Security-Policy"] = "default-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; img-src 'self' data:";
            response.Headers["Cache-Control"] = "no-store";
            if (!CanConnect(request)) throw new Problem(403, "请用打印主机的内网 IPv4 地址访问。");
            string path = request.Url.AbsolutePath;
            string method = request.HttpMethod;
            if (method == "GET" && path == "/") { Asset(c, "index.html", "text/html; charset=utf-8"); return; }
            if (method == "GET" && path == "/app.css") { Asset(c, "app.css", "text/css; charset=utf-8"); return; }
            if (method == "GET" && path == "/app.js") { Asset(c, "app.js", "text/javascript; charset=utf-8"); return; }
            if (method == "GET" && path == "/qr.js") { Asset(c, "qr.js", "text/javascript; charset=utf-8"); return; }
            if (method != "GET" && (method != "POST" || request.Headers["X-LanPrint"] != "1"))
                throw new Problem(403, "此请求不受支持。");
            if (method == "POST" && path == "/api/login") { SignIn(c); return; }
            var session = Authenticate(request);
            if (session == null) throw new Problem(401, "请输入访问码。");
            if (method == "POST" && path == "/api/logout") {
                response.AppendHeader("Set-Cookie", "lanprint=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0");
                Send(c, new { ok = true }); return;
            }
            if (method == "GET" && path == "/api/bootstrap") {
                lock (Gate) Send(c, new { admin = session.admin, paused = config.paused, maxMB = config.maxMB, printers = Enabled(session), office = Office.Available,
                    addresses = Interfaces().Select(n => "http://" + n.Address + ":" + Port + "/").Distinct().ToArray() });
                return;
            }
            if (method == "GET" && path == "/api/jobs") {
                lock (Gate) {
                    var list = store.All().Where(job => job.state != "draft" && job.state != "inspecting" && (session.admin || job.owner == session.owner))
                        .Reverse().Take(100).Select(job => PublicJob(job, CanRecall(job, session))).ToArray();
                    Send(c, list);
                }
                return;
            }
            if (method == "POST" && path == "/api/uploads") { Upload(c, session); return; }
            if (method == "POST" && path == "/api/text") { PrepareText(c, session); return; }
            if (path == "/api/access") {
                if (!session.admin) throw new Problem(403, "需要管理员权限。");
                if (method == "POST") UpdateAccess(c);
                else lock (Gate) Send(c, config.policy.ForAdmin(AccessPrinterNames()));
                return;
            }
            if (path == "/api/settings") {
                if (!session.admin) throw new Problem(403, "需要管理员权限。");
                if (method == "POST") UpdateSettings(c);
                else lock (Gate) Send(c, new { paused = config.paused, maxMB = config.maxMB, enabled = config.printers,
                    installed = catalog, ippUris = config.ippPrinters.ToDictionary(p => p.Key, p => p.Value.input ?? p.Value.uri),
                    ippResolved = config.ippPrinters.ToDictionary(p => p.Key, p => p.Value.uri) });
                return;
            }
            if (method == "POST" && path == "/api/printers/set-default") {
                if (!session.admin) throw new Problem(403, "需要管理员权限。");
                SetDefaultQueue(c);
                return;
            }
            var segments = path.Split('/');
            if (segments.Length == 4 && segments[1] == "api" && Id(segments[3])) {
                string id = segments[3];
                if (method == "GET" && segments[2] == "preview") {
                    Preview(c, id, session); return;
                }
                if (method == "POST" && segments[2] == "submit") { Submit(c, id, session); return; }
                if (method == "POST" && segments[2] == "recall") { Recall(c, id, session); return; }
                if (method == "POST" && segments[2] == "cancel") {
                    lock (Gate) {
                        var job = Owned(id, session);
                        if (job.state == "queued") State(job, "cancelled", null);
                        else if (job.state != "cancelled") throw new Problem(409, "任务已开始处理，无法从网页取消。");
                        Send(c, PublicJob(job));
                    }
                    return;
                }
            }
            throw new Problem(404, "找不到此页面。");
        } catch (Problem e) {
            response.StatusCode = e.Status;
            TryError(c, e.Message);
        } catch (Exception e) {
            Log(e.ToString());
            response.StatusCode = 500;
            TryError(c, "服务处理失败，请稍后再试。");
        } finally {
            try { response.Close(); } catch (Exception) { }
        }
    }
    static void TryError(HttpListenerContext c, string message)
    {
        try { Send(c, new { error = message }); } catch (Exception) { }
    }
    static void Send(HttpListenerContext c, object value) { Bytes(c, Utf8.GetBytes(Data.Json(value)), "application/json; charset=utf-8"); }
    static void Bytes(HttpListenerContext c, byte[] bytes, string type)
    {
        c.Response.ContentType = type;
        c.Response.ContentLength64 = bytes.Length;
        c.Response.OutputStream.Write(bytes, 0, bytes.Length);
    }
    static void Asset(HttpListenerContext c, string name, string type)
    {
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) {
            c.Response.ContentType = type;
            c.Response.ContentLength64 = stream.Length;
            stream.CopyTo(c.Response.OutputStream);
        }
    }
    static T ReadBody<T>(HttpListenerRequest request, int max)
    {
        if (request.ContentLength64 > max) throw new Problem(413, "请求体过大。");
        using (var memory = new MemoryStream()) {
            Copy(request.InputStream, memory, max);
            try { return Data.Parse<T>(Utf8.GetString(memory.ToArray())); }
            catch (ArgumentException) { throw new Problem(400, "请求格式有误。"); }
            catch (InvalidOperationException) { throw new Problem(400, "请求格式有误。"); }
        }
    }
    static void Copy(Stream source, Stream dest, long max)
    {
        var block = new byte[65536];
        long bytes = 0;
        int read;
        while ((read = source.Read(block, 0, block.Length)) > 0) {
            bytes += read;
            if (bytes > max) throw new Problem(413, "文件超过上传大小限制。");
            dest.Write(block, 0, read);
        }
        if (bytes == 0) throw new Problem(400, "文件或请求不能为空。");
    }
    static Job Owned(string id, Session session)
    {
        var job = store.Get(id);
        if (job == null || (!session.admin && job.owner != session.owner)) throw new Problem(404, "任务不存在或已过期。");
        return job;
    }
    static object PublicJob(Job j, bool canRecall = false)
    {
        return new { id = j.id, name = j.name, printer = j.printer, state = j.state, note = j.note,
            count = j.count, copies = j.copies, pages = j.pages, spoolId = j.spoolId, created = j.created, updated = j.updated,
            ipp = j.ippUri != null, ippStatus = j.ippStatus, ippStatusUnavailable = j.ippStatusUnavailable,
            office = Office.Supports(j.type), text = j.type == "text", pagePreview = Printing.IsPdf(j.type), canRecall = canRecall };
    }
    static bool CanRecall(Job job, Session session)
    {
        return job.owner == session.owner && Data.Now - job.updated < HistoryFileLifetime &&
            (job.state == "submitted" || job.state == "failed" || job.state == "cancelled" || job.state == "uncertain") &&
            File.Exists(Printing.DocumentPath(job)) && File.Exists(Printing.PreviewPath(job.id, 1));
    }
    static Printer[] Enabled(Session session)
    {
        if (!Active(session)) return new Printer[0];
        var direct = config.ippPrinters.Values.Select(p => p.capabilities);
        var visible = catalog.Where(printer => !config.ippPrinters.ContainsKey(printer.name)).Concat(direct)
            .Where(printer => config.printers.Contains(printer.name, StringComparer.OrdinalIgnoreCase));
        if (session.stamp == null) return visible.ToArray();
        var allowed = config.policy.AllowedPrinters(config.policy.Find(session.owner));
        return visible.Where(printer => allowed.Contains(printer.name)).ToArray();
    }

    static void Preview(HttpListenerContext c, string id, Session session)
    {
        int page = 1;
        string value = c.Request.QueryString["page"];
        if (value != null && !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out page))
            throw new Problem(400, "预览页码无效。");
        byte[] bytes = null;
        string path;
        lock (Gate) {
            if (!Active(session)) throw new Problem(401, "请重新登录。");
            var job = Owned(id, session);
            if (job.owner != session.owner || job.state != "draft") throw new Problem(404, "预览已过期。");
            if (page < 1 || page > job.count || (page > 1 && !Printing.IsPdf(job.type)))
                throw new Problem(400, "预览页码超出范围。");
            path = Printing.PreviewPath(id, page);
            if (File.Exists(path)) bytes = File.ReadAllBytes(path);
            else if (page == 1) throw new Problem(404, "预览已过期。");
        }
        if (bytes == null) {
            if (!Inspectors.WaitOne(0)) throw new Problem(503, "有其他文件正在处理，请稍后再试。");
            try {
                using (var proc = StartWorker("--preview", id, " " + page.ToString(CultureInfo.InvariantCulture)))
                    WaitForWorker(proc, 20000);
                lock (Gate) {
                    if (!Active(session)) throw new Problem(401, "请重新登录。");
                    var job = store.Get(id);
                    if (job == null) Data.Delete(path);
                    if (job == null || job.state != "draft") throw new Problem(404, "预览已过期。");
                    if (File.Exists(path)) bytes = File.ReadAllBytes(path);
                }
            } finally { Inspectors.Release(); }
        }
        if (bytes == null) throw new Problem(422, "无法生成这页预览，请重试。");
        Bytes(c, bytes, "image/jpeg");
    }

    static void Upload(HttpListenerContext c, Session session)
    {
        string raw = c.Request.Headers["X-File-Name"] ?? "";
        string name = Uri.UnescapeDataString(raw);
        if (name.Length > 180 || name.Any(ch => char.IsControl(ch) || ch == '/' || ch == '\\'))
            throw new Problem(400, "文件名无效或过长。");
        string ext = Path.GetExtension(name).ToLowerInvariant();
        string type = ext.Length > 0 ? ext.Substring(1) : "";
        bool office = Office.Supports(type);
        if (office && !Office.Available) throw new Problem(503, "打印主机尚未启用 Office 文件转换。");
        if (!office && type != "pdf" && type != "jpg" && type != "jpeg" && type != "png")
            throw new Problem(415, Office.Available ? "请选择 PDF、JPG、PNG、DOCX、PPTX 或 XLSX。" : "请选择 PDF、JPG 或 PNG。");
        PrepareDraft(c, session, name, type, c.Request.ContentLength64, (file, max) => Copy(c.Request.InputStream, file, max));
    }

    sealed class TextInput { public string text = null; }

    static void PrepareText(HttpListenerContext c, Session session)
    {
        var input = ReadBody<TextInput>(c.Request, 256 * 1024);
        if (input == null || string.IsNullOrWhiteSpace(input.text)) throw new Problem(400, "请先粘贴要打印的文本。");
        if (input.text.Length > TextPrinting.MaxCharacters) throw new Problem(413, "粘贴文本最多 40000 个字符。");
        var bytes = Utf8.GetBytes(input.text);
        string name = "粘贴文本 " + DateTime.Now.ToString("MM-dd HHmm", CultureInfo.InvariantCulture) + ".pdf";
        PrepareDraft(c, session, name, "text", bytes.Length, (file, max) => file.Write(bytes, 0, bytes.Length));
    }

    static void PrepareDraft(HttpListenerContext c, Session session, string name, string type, long length, Action<Stream, long> write)
    {
        if (!Inspectors.WaitOne(0)) throw new Problem(503, "有其他文件正在处理，请稍后再试。");
        var job = new Job { id = RandomHex(16), owner = session.owner, name = name, type = type, created = Data.Now };
        string source = Data.FileOf(job.id, "." + type);
        bool office = Office.Supports(type);
        bool saved = false;
        try {
            long max;
            lock (Gate) {
                if (!Active(session)) throw new Problem(401, "请重新登录。");
                if (config.paused) throw new Problem(409, "管理员已暂停接单。");
                max = 1048576L * config.maxMB;
                if (length > max) throw new Problem(413, "文件超过上传大小限制。");
                ReserveDraft(job, max);
                saved = true;
            }
            using (var file = new FileStream(source, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                write(file, max);
                file.Flush(true);
            }
            var result = RunWorker("--inspect", job, office ? Office.InspectTimeout : 35000);
            if (office) Office.Cleanup(job.id);
            if (result.stage != "done") throw new Problem(422, result.error ?? "文件检查超时。");
            if (office || type == "text") Data.Delete(source);
            lock (Gate) {
                job.count = result.count;
                State(job, "draft", null);
            }
        } catch {
            if (saved) RemoveDraft(job);
            throw;
        } finally { Inspectors.Release(); }
        Send(c, PublicJob(job));
    }

    static void Recall(HttpListenerContext c, string id, Session session)
    {
        if (!Inspectors.WaitOne(0)) throw new Problem(503, "有其他文件正在处理，请稍后再试。");
        Job draft = null;
        bool saved = false;
        FileStream document = null, preview = null;
        try {
            lock (Gate) {
                if (!Active(session)) throw new Problem(401, "请重新登录。");
                var original = store.Get(id);
                if (original == null || original.owner != session.owner)
                    throw new Problem(404, "找不到这份历史文件。");
                if (config.paused) throw new Problem(409, "管理员已暂停接单。");
                if (!CanRecall(original, session))
                    throw new Problem(409, "这份历史文件已过期或当前不可再次打印。");
                // Hold readable handles even if the history cleanup expires the source during the copy.
                var share = FileShare.Read | FileShare.Delete;
                document = new FileStream(Printing.DocumentPath(original), FileMode.Open, FileAccess.Read, share);
                preview = new FileStream(Printing.PreviewPath(original.id, 1), FileMode.Open, FileAccess.Read, share);
                draft = new Job { id = RandomHex(16), owner = session.owner, name = original.name,
                    type = original.type, count = original.count, created = Data.Now };
                ReserveDraft(draft, document.Length + preview.Length);
                saved = true;
            }
            CopyDraftFile(document, Printing.DocumentPath(draft));
            CopyDraftFile(preview, Printing.PreviewPath(draft.id, 1));
            lock (Gate) State(draft, "draft", null);
        } catch {
            if (saved) RemoveDraft(draft);
            throw;
        } finally {
            if (preview != null) preview.Dispose();
            if (document != null) document.Dispose();
            Inspectors.Release();
        }
        Send(c, PublicJob(draft));
    }

    static void CopyDraftFile(Stream source, string path)
    {
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
            source.CopyTo(file);
            file.Flush(true);
        }
    }

    // Called with Gate held.
    static void ReserveDraft(Job job, long bytes)
    {
        var jobs = store.All();
        var pending = jobs.Where(j => j.state == "draft" || j.state == "inspecting").ToArray();
        if (pending.Length >= 30 || pending.Count(j => j.owner == job.owner) >= 6)
            throw new Problem(429, "待确认文件过多，请稍后再试。");
        if (jobs.Count >= 1000) throw new Problem(503, "任务记录已满，请稍后再试。");
        if (new DriveInfo(Path.GetPathRoot(Data.Root)).AvailableFreeSpace < bytes + 268435456)
            throw new Problem(503, "打印主机磁盘空间不足。");
        State(job, "inspecting", null);
    }

    static void RemoveDraft(Job job)
    {
        lock (Gate) {
            DeleteFiles(job);
            store.Remove(job.id);
        }
    }

    static void Submit(HttpListenerContext c, string id, Session session)
    {
        var options = ReadBody<Options>(c.Request, 8192);
        lock (Gate) {
            if (!Active(session)) throw new Problem(401, "请重新登录。");
            var job = Owned(id, session);
            if (job.state == "draft") {
                if (job.owner != session.owner) throw new Problem(404, "任务不存在或已过期。");
                if (config.paused) throw new Problem(409, "管理员已暂停接单。");
                if (options == null || options.copies < 1 || options.copies > 10)
                    throw new Problem(400, "份数须在 1 至 10 之间。");
                var printer = Enabled(session).FirstOrDefault(p => p.name == options.printer);
                if (printer == null) throw new Problem(403, "当前账号无权使用这台打印机，或打印机已停用。");
                if (options.paper != "default" && !printer.sizes.Contains(options.paper)) throw new Problem(400, "所选纸张不可用。");
                if (options.color != "default" && (!printer.color || (options.color != "color" && options.color != "mono")))
                    throw new Problem(400, "所选颜色模式不可用。");
                if (options.duplex != "default" && (!printer.duplex || !new[] { "one", "long", "short" }.Contains(options.duplex)))
                    throw new Problem(400, "所选单双面模式不可用。");
                int[] pages = Pages(options.pages, job.count);
                if (printer.ippDirect && pages.Length != job.count && !printer.pageRanges)
                    throw new Problem(400, "这台打印机的 IPP 接口不支持指定页码，请打印整份文件。");
                if (pages.Length * options.copies > 500) throw new Problem(400, "每个任务最多打印 500 面，请减少页码或份数。");
                if (store.All().Count(j => j.state == "queued" || j.state == "sending") >= 50)
                    throw new Problem(429, "打印队列已满，请稍后再试。");
                job.printer = printer.name;
                if (printer.ippDirect) {
                    var binding = config.ippPrinters[printer.name];
                    job.ippUri = binding.uri;
                    job.ippUuid = binding.uuid;
                }
                job.paper = options.paper;
                job.color = options.color;
                job.duplex = options.duplex;
                job.pages = pages;
                job.copies = options.copies;
                State(job, "queued", null);
            } else if (job.state == "inspecting") throw new Problem(409, "文件仍在检查中。");
            Send(c, PublicJob(job));
        }
    }
    static int[] Pages(string value, int total)
    {
        if (string.IsNullOrWhiteSpace(value)) return Enumerable.Range(1, total).ToArray();
        if (value.Length > 256) throw new Problem(400, "页码范围过长。");
        var result = new SortedSet<int>();
        foreach (string term in value.Replace('，', ',').Replace('–', '-').Split(',')) {
            var range = term.Split('-');
            int first, last;
            if (range.Length > 2 || !int.TryParse(range[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out first))
                throw new Problem(400, "页码写法有误，例如 1,3-5。");
            last = first;
            if ((range.Length == 2 && !int.TryParse(range[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out last)) ||
                first < 1 || last < first || last > total)
                throw new Problem(400, "页码须在 1 至 " + total + " 范围内。");
            for (int i = first; i <= last; i++) result.Add(i);
        }
        return result.ToArray();
    }
    static void UpdateSettings(HttpListenerContext context)
    {
        var update = ReadBody<SettingsUpdate>(context.Request, 16384);
        if (update == null || update.printers == null || update.maxMB < 1 || update.maxMB > 100)
            throw new Problem(400, "上传上限须在 1 至 100 MB 之间。");
        Config previous;
        lock (Gate) previous = config;
        var valid = catalog.Select(p => p.name).Concat(previous.printers).Concat(previous.ippPrinters.Keys).ToArray();
        if (update.printers.Any(name => !valid.Contains(name))) throw new Problem(400, "选中的打印机已不可用。");
        var bindings = previous.ippPrinters;
        if (update.ippUris != null) {
            bindings = new Dictionary<string, IppPrinter>();
            foreach (var pair in update.ippUris) {
                if (!valid.Contains(pair.Key)) throw new Problem(400, "所选 IPP 打印机已不可用。");
                var input = (pair.Value ?? "").Trim();
                IppPrinter existing;
                if (previous.ippPrinters.TryGetValue(pair.Key, out existing) && (existing.input ?? existing.uri) == input) {
                    bindings.Add(pair.Key, existing);
                    continue;
                }
                try { bindings.Add(pair.Key, Ipp.Configure(input, pair.Key)); }
                catch (Problem) { throw; }
                catch (Exception e) {
                    Log("IPP capability query for " + pair.Key + ": " + e.Message);
                    throw new Problem(503, "无法读取「" + pair.Key + "」的 IPP 能力，请检查地址、网络和证书。");
                }
            }
        }
        lock (Gate) {
            if (!object.ReferenceEquals(previous, config)) throw new Problem(409, "设置已更新，请重新打开打印设置。");
            var replacement = new Config { paused = update.paused, maxMB = update.maxMB, printers = update.printers.Distinct().ToArray(),
                access = config.access, admin = config.admin, signingKey = config.signingKey, policy = config.policy, ippPrinters = bindings };
            Data.Write(Settings, replacement);
            config = replacement;
        }
        Send(context, new { ok = true });
    }

    static void SetDefaultQueue(HttpListenerContext context)
    {
        var input = ReadBody<Dictionary<string, string>>(context.Request, 4096);
        string name;
        if (input == null || !input.TryGetValue("printer", out name) || string.IsNullOrWhiteSpace(name))
            throw new Problem(400, "请选择打印机。");
        var printer = catalog.FirstOrDefault(queue => string.Equals(queue.name, name, StringComparison.OrdinalIgnoreCase));
        if (printer == null) throw new Problem(409, "当前未发现这台打印机，请重新打开打印设置。");
        if (!Monitor.TryEnter(DefaultPrinterGate)) throw new Problem(409, "正在设置另一台打印机，请稍后再试。");
        try {
            string encoded = Convert.ToBase64String(Utf8.GetBytes(printer.name));
            var info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--set-default-printer " + encoded) {
                UseShellExecute = false, CreateNoWindow = true
            };
            using (var proc = Process.Start(info)) {
                if (!WaitForWorker(proc, PrinterProbeTimeout) || proc.ExitCode != 0)
                    throw new Problem(503, "未能确认 Windows 默认打印机已更新。请检查打印机连接后再试。");
            }
            Log("Set Windows default printer: " + printer.name);
        } finally { Monitor.Exit(DefaultPrinterGate); }
        Send(context, new { printer = printer.name });
    }

    static string[] AccessPrinterNames()
    {
        return catalog.Select(p => p.name).Concat(config.printers)
            .Concat(config.ippPrinters.Keys)
            .Concat(config.policy.groups.SelectMany(group => group.printers))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    static void UpdateAccess(HttpListenerContext context)
    {
        var edit = ReadBody<AccessUpdate>(context.Request, 512 * 1024);
        AccessPolicy previous;
        HashSet<string> printers;
        lock (Gate) {
            previous = config.policy;
            printers = new HashSet<string>(AccessPrinterNames(), StringComparer.OrdinalIgnoreCase);
        }
        var policy = previous.Apply(edit, printers);
        lock (Gate) {
            if (!object.ReferenceEquals(previous, config.policy)) throw new Problem(409, "设置已更新，请重新打开用户与权限。");
            var replacement = new Config { paused = config.paused, maxMB = config.maxMB, printers = config.printers,
                access = config.access, admin = config.admin, signingKey = config.signingKey, policy = policy, ippPrinters = config.ippPrinters };
            Data.Write(Settings, replacement);
            config = replacement;
            Send(context, policy.ForAdmin(AccessPrinterNames()));
        }
    }

    static void RefreshPrinters()
    {
        while (true) {
            try {
#if TEST
                catalog = new[] {
                    new Printer { name = "Test Queue", capabilitiesKnown = true, color = true, duplex = true, sizes = new[] { "A4", "Letter" } },
                    new Printer { name = "Alternate Test Queue", capabilitiesKnown = true, sizes = new[] { "A4" } }
                };
#else
                RefreshPrinterCatalog();
#endif
            } catch (Exception e) { Log(e.Message); }
            Thread.Sleep(15000);
        }
    }
    static void RefreshPrinterCatalog()
    {
        var names = new HashSet<string>(Printing.InstalledNames(), StringComparer.OrdinalIgnoreCase);
        var results = catalog.Where(printer => names.Contains(printer.name))
            .ToDictionary(printer => printer.name, StringComparer.OrdinalIgnoreCase);
        PublishPrinters(results);
        Parallel.ForEach(names, new ParallelOptions { MaxDegreeOfParallelism = 4 }, name => {
            Printer latest = null;
            try {
                string encoded = Convert.ToBase64String(Utf8.GetBytes(name));
                var info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--probe-printer " + encoded) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Utf8
                };
                using (var proc = new Process { StartInfo = info }) {
                    proc.OutputDataReceived += delegate(object sender, DataReceivedEventArgs args) {
                        if (args.Data == null) return;
                        try {
                            var printer = Data.Parse<Printer>(args.Data);
                            if (printer == null || printer.name != name) return;
                            lock (results) {
                                latest = printer;
                                if (printer.capabilitiesKnown || !results.ContainsKey(name)) {
                                    results[name] = printer;
                                    PublishPrinters(results);
                                }
                            }
                        } catch (Exception e) { Log(name + ": " + e.Message); }
                    };
                    proc.Start();
                    proc.BeginOutputReadLine();
                    WaitForWorker(proc, PrinterProbeTimeout + 1000);
                    proc.WaitForExit(); // Drain the async stdout reader before using its final value.
                }
            } catch (Exception e) { Log(name + ": " + e.Message); }
            lock (results) {
                if (latest == null) results.Remove(name);
                else results[name] = latest;
                PublishPrinters(results);
            }
        });
    }
    static void PublishPrinters(Dictionary<string, Printer> results)
    {
        catalog = results.Values.OrderBy(printer => printer.name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
    static void State(Job job, string state, string note)
    {
        job.state = state;
        job.note = note;
        job.updated = Data.Now;
        store.Save(job);
    }
    static void Schedule()
    {
        bool recover = true;
        long cleanupAfter = 0;
        while (true) {
            try {
                lock (Gate) {
                    var all = store.All();
                    if (Data.Now >= cleanupAfter) {
                        Cleanup(all, recover);
                        cleanupAfter = Data.Now + 60;
                    }
                    recover = false;
                    foreach (var job in all) {
                        bool interrupted = job.state == "sending";
                        if ((!interrupted && job.state != "queued") || Busy.Count >= 4 || Busy.Contains(job.printer)) continue;
                        if (!interrupted && !config.printers.Contains(job.printer, StringComparer.OrdinalIgnoreCase)) {
                            State(job, "failed", "管理员已停用这台打印机。"); continue;
                        }
                        if (!interrupted) {
                            foreach (string ext in new[] { ".result", ".lookup", ".request" }) {
                                Data.Delete(Data.FileOf(job.id, ext));
                                if (File.Exists(Data.FileOf(job.id, ext))) throw new IOException("Cannot reset print worker state");
                            }
                            State(job, "sending", null);
                        }
                        Busy.Add(job.printer);
                        var selected = job;
                        StartThread(delegate { Dispatch(selected, interrupted); });
                    }
                    foreach (var job in all) {
                        if (Busy.Count >= 4) break;
                        if (job.state != "submitted" || job.ippStatus == null || job.ippStatus.state >= 7 ||
                            Data.Now - job.updated >= HistoryFileLifetime || Data.Now - job.ippChecked < 8 ||
                            !Busy.Add(job.printer)) continue;
                        var selected = job;
                        StartThread(delegate {
                            try { PollIpp(selected); }
                            catch (Exception e) { Log(e.ToString()); }
                            finally { lock (Gate) Busy.Remove(selected.printer); }
                        });
                    }
                }
            } catch (Exception e) { Log(e.ToString()); }
            Thread.Sleep(700);
        }
    }
    static void Dispatch(Job job, bool interrupted)
    {
        try {
            if (job.ippUri != null) {
                DispatchIpp(job, interrupted);
                return;
            }
            Result result;
            if (interrupted) result = ReadResult(job, ".result");
            else result = RunWorker("--print", job, 5 * 60000);
            if (result.spoolId > 0) job.spoolId = result.spoolId;
            if (result.stage == "done") {
                lock (Gate) State(job, "submitted", null);
            } else if ((!interrupted && result.stage == "prepare") || (interrupted && result.stage == "prepare" && result.error != null)) {
                lock (Gate) State(job, "failed", result.error ?? "未能准备打印文件。");
            } else {
                if (interrupted || result.stage != "prepare") {
                    int visible = RunWorker("--find", job, 10000).spoolId;
                    if (visible > 0) job.spoolId = visible;
                    lock (Gate) State(job, "uncertain", (visible > 0 ? "Windows 队列中找到该任务，但无法确认所有页面已提交。" :
                        "Windows 队列未能确认该任务。请先核对实际出纸，再决定是否重打。") + (result.error == null ? "" : " " + result.error));
                }
            }
        } catch (Exception e) {
            Log(e.ToString());
            lock (Gate) State(job, "uncertain", job.ippUri == null ? "处理被中断，请核对 Windows 打印队列。" :
                "无法确认 IPP 打印机是否收到任务。请先核对设备任务和实际出纸。");
        } finally { lock (Gate) Busy.Remove(job.printer); }
    }

    static void DispatchIpp(Job job, bool interrupted)
    {
        if (interrupted) {
            lock (Gate) State(job, "uncertain", "IPP 提交期间服务中断。请先核对设备任务和实际出纸。");
            return;
        }
        Uri target;
        try {
            target = Ipp.Address(job.ippUri);
            Ipp.VerifyDevice(target, job.ippUuid);
        } catch (Exception e) {
            Log("IPP preflight for " + job.id + ": " + e.Message);
            lock (Gate) State(job, "failed", "发送前无法核对 IPP 打印机，请检查连接和设备地址。");
            return;
        }
        bool photo = !Printing.IsPdf(job.type);
        string path = photo ? Data.FileOf(job.id, ".photo.pdf") : Printing.DocumentPath(job);
        try {
            FileStream input;
            try {
                if (photo && RunWorker("--photo-pdf", job, 35000).stage != "done")
                    throw new IOException("Photo conversion failed or timed out");
                input = File.OpenRead(path);
            } catch (Exception e) {
                Log("IPP preparation for " + job.id + ": " + e.Message);
                lock (Gate) State(job, "failed", photo ? "照片转 PDF 失败，未发送到打印机。" : "无法读取 PDF，未发送到打印机。");
                return;
            }
            using (var document = input) {
                var status = Ipp.Submit(target, job, document);
                lock (Gate) {
                    job.ippStatus = status;
                    State(job, "submitted", null);
                }
            }
        } catch (IppRejection e) {
            lock (Gate) State(job, "failed", "打印机拒绝了 IPP 提交（" + e.Message + "）。");
        } finally {
            if (photo) Data.Delete(path);
        }
    }

    static void PollIpp(Job job)
    {
        try {
            job.ippStatus = Ipp.Poll(Ipp.Address(job.ippUri), job);
            job.ippStatusUnavailable = false;
        } catch (Exception e) {
            if (!job.ippStatusUnavailable) Log("IPP status for " + job.id + ": " + e.Message);
            job.ippStatusUnavailable = true;
        }
        lock (Gate) {
            job.ippChecked = Data.Now;
            store.Save(job);
        }
    }

    static Result RunWorker(string mode, Job job, int timeout)
    {
        bool lookup = mode == "--find";
        string extension = lookup ? ".lookup" : ".result";
        Data.Delete(Data.FileOf(job.id, extension));
        Data.Write(Data.FileOf(job.id, ".request"), job);
        using (var proc = StartWorker(mode, job.id, "")) {
            if (!WaitForWorker(proc, timeout)) {
                var last = ReadResult(job, extension);
                if (last.stage != "done") last.error = "处理超时。";
                return last;
            }
        }
        return ReadResult(job, extension);
    }
    static Process StartWorker(string mode, string id, string extra)
    {
        string root = Data.Root.TrimEnd('\\') + "\\.";
        return Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
            mode + " \"" + root + "\" " + id + extra) { UseShellExecute = false, CreateNoWindow = true });
    }
    static bool WaitForWorker(Process proc, int timeout)
    {
        if (proc.WaitForExit(timeout)) return true;
        try { proc.Kill(); } catch (InvalidOperationException) { }
        proc.WaitForExit();
        return false;
    }
    static Result ReadResult(Job job, string extension)
    {
        string path = Data.FileOf(job.id, extension);
        return File.Exists(path) ? Data.Read<Result>(path) : new Result();
    }
    static void Cleanup(IEnumerable<Job> jobs, bool recovery)
    {
        foreach (var job in jobs) {
            long age = Data.Now - job.updated;
            if ((job.state == "inspecting" && recovery) || (job.state == "draft" && age >= Hour)) {
                DeleteFiles(job);
                store.Remove(job.id);
            } else if (job.state != "queued" && job.state != "sending" && job.state != "inspecting" && age >= HistoryFileLifetime) {
                DeleteFiles(job);
                if (age >= 7 * 24 * Hour) store.Remove(job.id);
            } else if (job.state == "queued" && age >= 24 * Hour) {
                State(job, "cancelled", "排队超过 24 小时，任务已过期。");
                DeleteFiles(job);
            }
        }
    }
    static void DeleteFiles(Job job)
    {
        foreach (var file in Directory.EnumerateFiles(Data.Jobs, job.id + ".*")) Data.Delete(file);
        if (Office.Supports(job.type)) Office.Cleanup(job.id);
    }
}

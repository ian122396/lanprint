using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;

sealed class IppPrinter
{
    public string input;
    public string uri;
    public string uuid;
    public Printer capabilities;
}

sealed class IppStatus
{
    public int id;
    public int state;
    public string[] jobReasons;
    public string[] printerReasons;
}

static class Ipp
{
    const int PrintJob = 2, GetJob = 9, GetPrinter = 11;
    const byte Integer = 0x21, Boolean = 0x22, EnumTag = 0x23, Range = 0x33;
    const byte Name = 0x42, Keyword = 0x44, UriTag = 0x45, Charset = 0x47, Language = 0x48, Mime = 0x49;
    const string Pdf = "application/pdf";
    const int MaxResponse = 256 * 1024;
    static readonly Dictionary<string, string> Papers = new Dictionary<string, string> {
        { "A4", "iso_a4_210x297mm" }, { "A3", "iso_a3_297x420mm" }, { "A5", "iso_a5_148x210mm" },
        { "Letter", "na_letter_8.5x11in" }, { "Legal", "na_legal_8.5x14in" }
    };

    public static Uri Address(string value)
    {
        Uri uri;
        IPAddress address;
        if (!Uri.TryCreate(value, UriKind.Absolute, out uri) ||
            (uri.Scheme != "ipp" && uri.Scheme != "ipps") || !IPAddress.TryParse(uri.Host, out address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath == "/" || uri.Port == 0)
            throw new Problem(400, "请输入打印机的内网 IPv4，或包含内网 IPv4 和路径的 IPP/IPPS 地址。");
        var ip = address.GetAddressBytes();
        if (ip[0] == 10 || (ip[0] == 172 && ip[1] >= 16 && ip[1] <= 31) || (ip[0] == 192 && ip[1] == 168))
            return uri;
#if TEST
        if (IPAddress.IsLoopback(address)) return uri;
#endif
        throw new Problem(400, "IPP 地址须使用打印机的私有内网 IPv4。");
    }

    public static IppPrinter Discover(Uri uri, string name)
    {
        var result = PrinterAttributes(uri, "printer-uuid", "document-format-supported",
            "sides-supported", "print-color-mode-supported", "media-supported", "page-ranges-supported");
        if (!result.Strings("document-format-supported").Contains(Pdf))
            throw new Problem(400, "该打印机未报告支持直接打印 PDF。");
        string uuid = result.Strings("printer-uuid").FirstOrDefault();
        if (string.IsNullOrWhiteSpace(uuid)) throw new Problem(400, "打印机未返回设备 UUID，无法核对直连目标。");
        return new IppPrinter {
            uri = uri.AbsoluteUri, uuid = uuid,
            capabilities = new Printer {
                name = name, capabilitiesKnown = true, ippDirect = true,
                pageRanges = result.Number("page-ranges-supported") == 1,
                duplex = result.Strings("sides-supported").Contains("two-sided-long-edge") &&
                         result.Strings("sides-supported").Contains("two-sided-short-edge"),
                color = result.Strings("print-color-mode-supported").Contains("color") &&
                        result.Strings("print-color-mode-supported").Contains("monochrome"),
                sizes = Papers.Where(p => result.Strings("media-supported").Contains(p.Value)).Select(p => p.Key).ToArray()
            }
        };
    }

    public static IppPrinter Configure(string input, string name)
    {
        IPAddress address;
        if (!IPAddress.TryParse(input, out address) || address.ToString() != input ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) {
            var configured = Discover(Address(input), name);
            configured.input = input;
            return configured;
        }

        string[] candidates = {
            "ipps://" + input + ":631/ipp/print", "ipps://" + input + ":443/ipp/print",
            "ipps://" + input + ":631/ipp", "ipps://" + input + ":443/ipp",
            "ipp://" + input + ":631/ipp/print", "ipp://" + input + ":631/ipp"
        };
        Problem capabilitiesError = null;
        foreach (string candidate in candidates) {
            var uri = Address(candidate);
            try {
                var configured = Discover(uri, name);
                configured.input = input;
                return configured;
            } catch (Problem e) {
                capabilitiesError = e;
            } catch (WebException) {
                // Try another endpoint when connectivity or certificate validation fails.
            } catch (IOException) {
                // A server can respond at the guessed path without offering a usable IPP endpoint.
            }
        }
        if (capabilitiesError != null) throw capabilitiesError;
        throw new Problem(503, "未在「" + name + "」的 IP 上发现可用的 IPP 服务，请检查网络，或填写完整 IPP 地址。");
    }

    public static void VerifyDevice(Uri uri, string expectedUuid)
    {
        var result = PrinterAttributes(uri, "printer-uuid");
        if (!result.Strings("printer-uuid").Contains(expectedUuid, StringComparer.OrdinalIgnoreCase))
            throw new IOException("IPP device UUID mismatch");
    }

    public static IppStatus Submit(Uri uri, Job job, Stream document)
    {
        var result = Exchange(uri, PrintJob, message => {
            message.Text(Name, "job-name", "LanPrint-" + job.id);
            message.Text(Mime, "document-format", Pdf);
            message.Write(Boolean, "ipp-attribute-fidelity", new byte[] { 1 });
            message.Group(2);
            message.Write(Integer, "copies", NumberBytes(job.copies));
            if (job.copies > 1 && job.pages.Length > 1)
                message.Text(Keyword, "multiple-document-handling", "separate-documents-collated-copies");
            if (job.paper != "default") message.Text(Keyword, "media", Papers[job.paper]);
            if (job.color != "default") message.Text(Keyword, "print-color-mode", job.color == "mono" ? "monochrome" : "color");
            if (job.duplex != "default")
                message.Text(Keyword, "sides", job.duplex == "one" ? "one-sided" :
                    job.duplex == "long" ? "two-sided-long-edge" : "two-sided-short-edge");
            if (job.pages.Length != job.count) {
                int first = job.pages[0], last = first;
                string name = "page-ranges";
                foreach (int page in job.pages.Skip(1)) {
                    if (page == last + 1) { last = page; continue; }
                    message.Write(Range, name, NumberBytes(first).Concat(NumberBytes(last)).ToArray());
                    name = "";
                    first = last = page;
                }
                message.Write(Range, name, NumberBytes(first).Concat(NumberBytes(last)).ToArray());
            }
        }, document);
        var status = JobStatus(result);
        if (status.id <= 0) throw new IOException("IPP response missing job ID");
        return status;
    }

    public static IppStatus Poll(Uri uri, Job job)
    {
        var printer = PrinterAttributes(uri, "printer-uuid", "printer-state-reasons");
        if (!printer.Strings("printer-uuid").Contains(job.ippUuid, StringComparer.OrdinalIgnoreCase))
            throw new IOException("IPP device UUID mismatch");
        var result = Exchange(uri, GetJob, message => {
            message.Write(Integer, "job-id", NumberBytes(job.ippStatus.id));
            message.Keys("job-id", "job-state", "job-state-reasons");
        }, null);
        var status = JobStatus(result);
        if (status.id != job.ippStatus.id || status.state < 3 || status.state > 9)
            throw new IOException("IPP response has invalid job status");
        if (status.state < 7) status.printerReasons = Reasons(printer, "printer-state-reasons");
        return status;
    }

    static IppStatus JobStatus(Reply result)
    {
        return new IppStatus {
            id = result.Number("job-id"), state = result.Number("job-state"),
            jobReasons = Reasons(result, "job-state-reasons")
        };
    }

    static string[] Reasons(Reply result, string name)
    {
        return result.Strings(name).Where(reason => reason.Length <= 127 && reason != "none")
            .Distinct().Take(20).ToArray();
    }

    static Reply PrinterAttributes(Uri uri, params string[] keys)
    {
        return Exchange(uri, GetPrinter, message => {
            message.Text(Mime, "document-format", Pdf);
            message.Keys(keys);
        }, null);
    }

    static Reply Exchange(Uri uri, int operation, Action<Message> attributes, Stream document)
    {
        byte[] header;
        using (var data = new MemoryStream()) {
            data.WriteByte(1);
            data.WriteByte(1);
            Short(data, operation);
            var requestId = NumberBytes(1);
            data.Write(requestId, 0, requestId.Length);
            var message = new Message(data);
            message.Group(1);
            message.Text(Charset, "attributes-charset", "utf-8");
            message.Text(Language, "attributes-natural-language", "en");
            message.Text(UriTag, "printer-uri", uri.AbsoluteUri);
            message.Text(Name, "requesting-user-name", "LanPrint");
            attributes(message);
            message.Group(3);
            header = data.ToArray();
        }
        var target = new UriBuilder(uri) { Scheme = uri.Scheme == "ipps" ? "https" : "http",
            Port = uri.Port > 0 ? uri.Port : 631 }.Uri;
        var request = (HttpWebRequest)WebRequest.Create(target);
        request.Method = "POST";
        request.ContentType = "application/ipp";
        request.Accept = "application/ipp";
        request.AllowAutoRedirect = false;
        request.AllowWriteStreamBuffering = false;
        request.KeepAlive = false;
        request.Proxy = null;
        // Some printer firmware rejects Expect: 100-continue before reading the IPP request.
        request.ServicePoint.Expect100Continue = false;
        request.Timeout = document == null ? 3500 : 20000;
        request.ReadWriteTimeout = request.Timeout;
        request.ContentLength = header.Length + (document == null ? 0 : document.Length);
        using (var deadline = new Timer(_ => request.Abort(), null, request.Timeout, Timeout.Infinite)) {
            using (var upload = request.GetRequestStream()) {
                upload.Write(header, 0, header.Length);
                if (document != null) document.CopyTo(upload);
            }
            using (var response = (HttpWebResponse)request.GetResponse()) {
                if (response.StatusCode != HttpStatusCode.OK ||
                    !response.ContentType.Split(';')[0].Trim().Equals("application/ipp", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Invalid IPP HTTP response");
                using (var stream = response.GetResponseStream())
                using (var bytes = new MemoryStream()) {
                    var buffer = new byte[4096];
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) != 0) {
                        if (bytes.Length + read > MaxResponse) throw new IOException("IPP response too large");
                        bytes.Write(buffer, 0, read);
                    }
                    return new Reply(bytes.ToArray());
                }
            }
        }
    }

    static byte[] NumberBytes(int value) { return BitConverter.GetBytes(IPAddress.HostToNetworkOrder(value)); }
    static void Short(Stream stream, int value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    sealed class Message
    {
        readonly Stream data;
        public Message(Stream data) { this.data = data; }
        public void Group(byte tag) { data.WriteByte(tag); }
        public void Text(byte tag, string name, string value) { Write(tag, name, Encoding.UTF8.GetBytes(value)); }
        public void Write(byte tag, string name, byte[] value)
        {
            var key = Encoding.ASCII.GetBytes(name);
            data.WriteByte(tag);
            Short(data, key.Length);
            data.Write(key, 0, key.Length);
            Short(data, value.Length);
            data.Write(value, 0, value.Length);
        }
        public void Keys(params string[] keys)
        {
            string name = "requested-attributes";
            foreach (var key in keys) { Text(Keyword, name, key); name = ""; }
        }
    }

    sealed class Reply
    {
        readonly Dictionary<string, List<byte[]>> values = new Dictionary<string, List<byte[]>>();
        public Reply(byte[] data)
        {
            if (data.Length < 9 || IPAddress.NetworkToHostOrder(BitConverter.ToInt32(data, 4)) != 1)
                throw new IOException("Invalid IPP response header");
            int status = data[2] * 256 + data[3];
            int offset = 8, group = 0;
            string name = "";
            while (offset < data.Length) {
                int tag = data[offset++];
                if (tag == 3) {
                    if (status >= 0x400 && status < 0x500) throw new IppRejection(status);
                    if (status >= 0x100) throw new IOException("Unexpected IPP status 0x" + status.ToString("X4"));
                    return;
                }
                if (tag < 0x10) { group = tag; name = ""; continue; }
                var key = ReadValue(data, ref offset);
                if (key.Length > 0) name = Encoding.UTF8.GetString(key);
                var value = ReadValue(data, ref offset);
                if ((group != 2 && group != 4) || name.Length == 0 ||
                    (tag != Integer && tag != Boolean && tag != EnumTag && tag < 0x40)) continue;
                List<byte[]> entries;
                if (!values.TryGetValue(name, out entries)) values[name] = entries = new List<byte[]>();
                entries.Add(value);
            }
            throw new IOException("IPP response missing end tag");
        }
        static byte[] ReadValue(byte[] data, ref int offset)
        {
            if (offset + 2 > data.Length) throw new IOException("Truncated IPP attribute length");
            int length = data[offset] * 256 + data[offset + 1];
            offset += 2;
            if (offset + length > data.Length) throw new IOException("Truncated IPP attribute");
            var value = new byte[length];
            Buffer.BlockCopy(data, offset, value, 0, length);
            offset += length;
            return value;
        }
        public string[] Strings(string name)
        {
            List<byte[]> entries;
            return values.TryGetValue(name, out entries) ? entries.Select(Encoding.UTF8.GetString).ToArray() : new string[0];
        }
        public int Number(string name)
        {
            List<byte[]> entries;
            if (!values.TryGetValue(name, out entries)) return 0;
            var value = entries[0];
            if (value.Length == 1) return value[0];
            return value.Length == 4 ? IPAddress.NetworkToHostOrder(BitConverter.ToInt32(value, 0)) : 0;
        }
    }
}

sealed class IppRejection : IOException
{
    public IppRejection(int status) : base("IPP 0x" + status.ToString("X4")) { }
}

"""Exercise IPP without sending documents to a physical printer."""
import http.cookiejar
from io import BytesIO
from PIL import Image
from pypdf import PdfReader
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request


UUID = b"urn:uuid:6d081b3b-f535-4ce8-b55b-f8ed0853a55c"


def attribute(tag, name, value):
    key = name.encode()
    if isinstance(value, int):
        value = struct.pack("!i", value)
    return struct.pack("!BH", tag, len(key)) + key + struct.pack("!H", len(value)) + value


def attributes(data):
    offset, name = 8, ""
    result = {}
    while data[offset] != 3:
        tag = data[offset]
        offset += 1
        if tag < 16:
            continue
        length = struct.unpack_from("!H", data, offset)[0]
        offset += 2
        if length:
            name = data[offset:offset + length].decode()
        offset += length
        length = struct.unpack_from("!H", data, offset)[0]
        offset += 2
        result.setdefault(name, []).append(data[offset:offset + length])
        offset += length
    return result, data[offset + 1:]


class Printer(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def handle_expect_100(self):
        self.server.unexpected_headers += 1
        self.send_error(417)
        return False

    def do_POST(self):
        data = self.rfile.read(int(self.headers["Content-Length"]))
        if self.path != "/ipp":
            self.send_error(404)
            return
        operation = struct.unpack_from("!H", data, 2)[0]
        args, document = attributes(data)
        reply = b"\x01\x01\x00\x00" + data[4:8]
        if operation == 11:
            reply += b"\x04" + attribute(0x45, "printer-uuid", UUID)
            reply += attribute(0x49, "document-format-supported", b"application/pdf")
            reply += attribute(0x44, "printer-state-reasons", b"media-empty-error")
            reply += attribute(0x44, "", b"media-needed-error")
        elif operation == 2:
            self.server.prints.append((args, document))
            self.server.received.set()
            if self.server.hold_reply:
                self.server.release_reply.wait(timeout=15)
                self.close_connection = True
                return
            if self.server.lose_reply:
                self.close_connection = True
                return
            reply += self.status()
        elif operation == 9:
            assert args["job-id"] == [struct.pack("!i", 81)]
            self.server.polls += 1
            reply += self.status()
        else:
            raise AssertionError(f"unexpected operation {operation}")
        reply += b"\x03"
        self.send_response(200)
        self.send_header("Content-Type", "application/ipp")
        self.send_header("Content-Length", str(len(reply)))
        self.end_headers()
        self.wfile.write(reply)

    def status(self):
        state = 9 if self.server.finished else 6
        reason = b"job-completed-successfully" if self.server.finished else b"printer-stopped"
        return (b"\x02" + attribute(0x21, "job-id", 81) +
                attribute(0x23, "job-state", state) + attribute(0x44, "job-state-reasons", reason))


def until(check, timeout=18):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        value = check()
        if value:
            return value
        time.sleep(0.25)
    raise AssertionError("Timed out waiting for expected state")


def test(exe, root, printer):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    url = f"http://127.0.0.1:{port}"
    command = [str(exe), "--quiet", "--port", str(port), "--data", str(root)]
    process = subprocess.Popen(command)
    admin = urllib.request.build_opener(urllib.request.ProxyHandler({}),
                                       urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    regular = urllib.request.build_opener(urllib.request.ProxyHandler({}),
                                         urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))

    def request(browser, path, payload=None, expected=200):
        headers = {"X-LanPrint": "1", "Content-Type": "application/json"} if payload is not None else {}
        data = json.dumps(payload).encode() if payload is not None else None
        try:
            reply = browser.open(urllib.request.Request(url + path, data, headers), timeout=10)
        except urllib.error.HTTPError as error:
            reply = error
        with reply:
            body = reply.read()
            assert reply.code == expected, (path, reply.code, body[:250])
            return json.loads(body) if reply.headers.get_content_type() == "application/json" else body

    def ready():
        try:
            return request(admin, "/")
        except OSError:
            return False

    def job(job_id):
        return next((item for item in request(regular, "/api/jobs") if item["id"] == job_id), {})

    def create_job():
        return request(regular, "/api/text", {"text": "IPP smoke test"})["id"]

    try:
        until(ready)
        config = json.loads((root / "settings.json").read_text("utf-8"))
        request(admin, "/api/login", {"code": config["admin"]})
        request(regular, "/api/login", {"code": config["access"]})
        queue = "Test Queue"
        uri = f"ipp://127.0.0.1:{printer.server_port}/ipp"
        until(lambda: request(admin, "/api/settings")["installed"])
        settings = {"printers": [queue], "maxMB": 30, "paused": False, "ippUris": {queue: uri}}
        request(regular, "/api/settings", settings, 403)
        request(admin, "/api/settings", settings)
        raw_ip = "127.0.0.1"
        settings["ippUris"][queue] = raw_ip
        request(admin, "/api/settings", settings)
        detected = request(admin, "/api/settings")
        assert detected["ippUris"][queue] == raw_ip and detected["ippResolved"][queue] == uri
        assert len(printer.prints) == 0
        assert request(regular, "/api/bootstrap")["printers"][0]["ippDirect"]

        options = {"printer": queue, "copies": 1, "paper": "default", "duplex": "default", "color": "default"}
        first = request(regular, "/api/text", {"text": "Line of text\n" * 150})["id"]
        for invalid in (0, 501, 2147483647):
            request(regular, "/api/submit/" + first, {**options, "copies": invalid}, 400)
        assert not printer.prints
        for _ in range(3):
            request(regular, "/api/submit/" + first, {**options, "copies": 25})
        until(lambda: (job(first).get("ippStatus") or {}).get("printerReasons"))
        item = job(first)
        assert item["ippStatus"]["state"] == 6 and item["ippStatus"]["id"] == 81
        assert "media-empty-error" in item["ippStatus"]["printerReasons"]
        assert item["spoolId"] == 0 and len(printer.prints) == 1
        args, pdf = printer.prints[0]
        assert item["count"] > 1 and args["copies"] == [struct.pack("!i", 25)]
        assert args["multiple-document-handling"] == [b"separate-documents-collated-copies"]
        assert args["ipp-attribute-fidelity"] == [b"\x01"]
        assert args["document-format"] == [b"application/pdf"] and pdf.startswith(b"%PDF-")

        printer.finished = True
        until(lambda: (job(first).get("ippStatus") or {}).get("state") == 9)
        for ext in ("png", "jpg", "jpeg"):
            data = BytesIO()
            if ext == "png":
                photo = Image.new("RGBA", (120, 60), (0, 0, 0, 0))
                photo.paste("red", (40, 10, 80, 50))
                photo.save(data, "PNG")
            else:
                orientation = Image.Exif()
                orientation[274] = 6
                Image.new("RGB", (120, 60), "red").save(data, "JPEG", exif=orientation)
            headers = {"X-LanPrint": "1", "X-File-Name": "photo." + ext, "Content-Type": "application/octet-stream"}
            with regular.open(urllib.request.Request(url + "/api/uploads", data.getvalue(), headers)) as response:
                photo_id = json.load(response)["id"]
            before = len(printer.prints)
            request(regular, "/api/submit/" + photo_id, options)
            until(lambda: job(photo_id).get("state") == "submitted")
            assert len(printer.prints) == before + 1 and job(photo_id)["spoolId"] == 0
            args, pdf = printer.prints[-1]
            assert args["document-format"] == [b"application/pdf"]
            pages = PdfReader(BytesIO(pdf), strict=True).pages
            assert len(pages) == 1
            page = pages[0]
            assert (page.mediabox.width > page.mediabox.height) == (ext == "png")
            image = page.images[0].image
            assert image.size == ((120, 60) if ext == "png" else (60, 120))
            if ext == "png":
                assert min(image.getpixel((5, 5))) > 240 and image.getpixel((60, 30))[1] < 20
            recalled = request(regular, "/api/recall/" + photo_id, {})
            assert recalled["count"] == 1 and not recalled["pagePreview"]
            assert not (root / "files" / (photo_id + ".photo.pdf")).exists()
        photo_count = 3
        printer.lose_reply = True
        second = create_job()
        request(regular, "/api/submit/" + second, options)
        until(lambda: job(second).get("state") == "uncertain")
        assert len(printer.prints) == 2 + photo_count and job(second)["spoolId"] == 0

        assert "multiple-document-handling" not in printer.prints[-1][0]

        # Interrupt the service after the printer receives the file but before the reply.
        printer.hold_reply = True
        printer.received.clear()
        third = create_job()
        request(regular, "/api/submit/" + third, options)
        assert printer.received.wait(timeout=12)
        assert job(third)["state"] == "sending"
        process.terminate()
        process.wait(timeout=10)
        printer.release_reply.set()
        process = subprocess.Popen(command)
        until(ready)
        until(lambda: job(third).get("state") == "uncertain")

        request(admin, "/api/settings", {**settings, "ippUris": {}})
        request(regular, "/api/submit/" + second, options)
        request(regular, "/api/submit/" + third, options)
        assert job(second)["state"] == "uncertain" and job(second)["spoolId"] == 0
        assert job(third)["state"] == "uncertain" and job(third)["spoolId"] == 0
        assert all(not (root / "files" / (key + ".request")).exists() for key in (first, second, third))
        control = create_job()
        request(regular, "/api/submit/" + control, {**options, "copies": 500})
        until(lambda: job(control).get("spoolId") == 812)
        assert len(printer.prints) == 3 + photo_count
        assert printer.unexpected_headers == 0
        print("PASS: IPP PDF, photos and recall, device job state and paper reasons, permission, response loss and no fallback")
    finally:
        if process.poll() is None:
            process.terminate()
            process.wait(timeout=10)


if __name__ == "__main__":
    with ThreadingHTTPServer(("127.0.0.1", 631), Printer) as printer, tempfile.TemporaryDirectory() as root:
        printer.prints, printer.polls, printer.finished, printer.lose_reply = [], 0, False, False
        printer.hold_reply = False
        printer.unexpected_headers = 0
        printer.received, printer.release_reply = threading.Event(), threading.Event()
        threading.Thread(target=printer.serve_forever, daemon=True).start()
        try:
            test(Path(sys.argv[1]).resolve(), Path(root), printer)
        finally:
            printer.shutdown()

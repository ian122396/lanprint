"""Run against a -Test build with LANPRINT_SOFFICE set to soffice.com.

Fixture dependencies: python-docx, python-pptx, openpyxl, pypdf.
Usage: python office-check.py path/to/LanPrint.exe
"""
from contextlib import closing
import http.cookiejar
import json
import os
from pathlib import Path
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

from docx import Document
from openpyxl import Workbook
from pptx import Presentation
from pypdf import PdfReader


def fixtures(root):
    titles = ["校园打印第一页", "校园打印第二页"]
    word = Document()
    word.add_paragraph(titles[0])
    word.add_page_break()
    word.add_paragraph(titles[1])
    word.save(root / "校内通知.DOCX")

    slides = Presentation()
    for title in titles:
        slides.slides.add_slide(slides.slide_layouts[0]).shapes.title.text = title
    slides.save(root / "演示.pptx")

    book = Workbook()
    sheets = (book.active, book.create_sheet())
    for sheet, title in zip(sheets, titles):
        sheet["A1"] = title
        sheet["Z90"] = "OUTSIDE_PRINT_AREA"
        sheet.print_area = "A1:D8"
        sheet.page_setup.paperSize = sheet.PAPERSIZE_A4
        sheet.page_setup.orientation = sheet.ORIENTATION_LANDSCAPE
    book.save(root / "表格.xlsx")
    return titles


def run(exe, root):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    base = f"http://127.0.0.1:{port}"
    data = root / "打印 测试数据"
    files = data / "files"
    args = [str(exe), "--quiet", "--port", str(port), "--data", str(data)]
    direct = urllib.request.ProxyHandler({})

    def client():
        return urllib.request.build_opener(direct, urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))

    def req(opener, path, payload=None, upload=None, status=200):
        headers = {}
        if upload is not None:
            name, payload = upload
            headers = {"Content-Type": "application/octet-stream", "X-File-Name": urllib.parse.quote(name)}
        elif payload is not None:
            payload = json.dumps(payload).encode("utf-8")
            headers = {"Content-Type": "application/json"}
        if payload is not None:
            headers["X-LanPrint"] = "1"
        request = urllib.request.Request(base + path, payload, headers)
        try:
            response = opener.open(request, timeout=90)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            body = response.read()
            assert response.code == status, (path, response.code, status, body[:300])
            return json.loads(body) if response.headers.get_content_type() == "application/json" else body

    def wait_for(condition, attempts=40):
        for _ in range(attempts):
            if condition():
                return
            time.sleep(0.25)
        raise AssertionError("Timed out waiting for the local test server")

    def home():
        try:
            return "内网打印台" in req(client(), "/").decode("utf-8")
        except (OSError, urllib.error.URLError):
            return False

    def stop(process):
        if process.poll() is None:
            process.terminate()
            process.wait(timeout=10)

    def login(code):
        opener = client()
        req(opener, "/api/login", {"code": code})
        return opener

    titles = fixtures(root)
    proc = subprocess.Popen(args)
    try:
        wait_for(home)
        config = json.loads((data / "settings.json").read_text(encoding="utf-8"))
        admin = login(config["admin"])
        user = login(config["access"])
        other = login(config["access"])
        assert req(user, "/api/bootstrap")["office"]
        wait_for(lambda: req(admin, "/api/settings")["installed"])
        req(admin, "/api/settings", {"printers": ["Test Queue"], "maxMB": 30})

        for kind, filename in (("docx", "校内通知.DOCX"), ("pptx", "演示.pptx"), ("xlsx", "表格.xlsx")):
            source = (root / filename).read_bytes()
            job = req(user, "/api/uploads", upload=(filename, source))
            assert job["name"] == filename and job["state"] == "draft" and job["office"] and job["count"] == 2, job
            stem = files / job["id"]
            pdf = PdfReader(stem.with_suffix(".pdf"))
            assert len(pdf.pages) == 2
            for title, page in zip(titles, pdf.pages):
                text = "".join(page.extract_text().split())
                assert title in text and "OUTSIDE_PRINT_AREA" not in text, (kind, text)
                if kind == "xlsx":
                    assert page.mediabox.width > page.mediabox.height
            assert not stem.with_suffix("." + kind).exists()
            assert not stem.with_suffix(".office-work").exists()
            path = "/api/preview/" + job["id"]
            first = req(user, path)
            second = req(user, path + "?page=2")
            assert first.startswith(b"\xff\xd8") and second.startswith(b"\xff\xd8") and first != second
            req(user, path + "?page=3", status=400)
            req(other, path + "?page=2", status=404)
            print(f"{kind.upper()}: two Chinese pages, correct PDF content and distinct JPEG previews")

        req(user, "/api/uploads", upload=("broken.docx", b"broken"), status=422)
        req(user, "/api/uploads", upload=("wrong.pptx", (root / "校内通知.DOCX").read_bytes()), status=422)
        req(user, "/api/uploads", upload=("legacy.doc", b"unsupported"), status=415)
        assert len(list(files.glob("*.pdf"))) == 3
        assert not list(files.glob("*.office-work"))
        for name in ("regression.pdf", "regression.jpg", "regression.png"):
            if name.endswith(".pdf"):
                binary = stem.with_suffix(".pdf").read_bytes()
            elif name.endswith(".jpg"):
                binary = first
            else:
                import base64
                binary = base64.b64decode(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a6lEAAAAASUVORK5CYII="
                )
            original = req(other, "/api/uploads", upload=(name, binary))
            assert not original["office"] and original["count"] == (2 if name.endswith(".pdf") else 1)
            assert req(other, "/api/preview/" + original["id"]).startswith(b"\xff\xd8")
        print("Malformed, mislabeled and legacy Office uploads rejected; PDF/JPG/PNG regression checks passed")

        stop(proc)
        no_office = {key: value for key, value in os.environ.items() if key != "LANPRINT_SOFFICE"}
        proc = subprocess.Popen(args, env=no_office)
        wait_for(home)
        assert not req(user, "/api/bootstrap")["office"]
        req(user, "/api/uploads", upload=("disabled.xlsx", source), status=503)
        assert req(user, path + "?page=2") == second
        wait_for(lambda: req(user, "/api/bootstrap")["printers"])
        options = {"printer": "Test Queue", "copies": 2, "pages": "3",
                   "paper": "A4", "color": "default", "duplex": "default"}
        req(user, "/api/submit/" + job["id"], options, status=400)
        options["pages"] = "2"
        queued = req(user, "/api/submit/" + job["id"], options)
        assert queued["pages"] == [2] and queued["copies"] == 2, queued
        wait_for(lambda: any(item["id"] == job["id"] and item["state"] == "submitted" and item["spoolId"] == 812
                             for item in req(user, "/api/jobs")))
        print("Stored Office PDF survives restart without the converter and renders page 2 for simulated printing")

        history = req(user, "/api/jobs")
        assert len(history) == 1 and history[0]["canRecall"]
        same_job = "/api/recall/" + job["id"]
        req(other, same_job, {}, status=404)
        assert not req(admin, "/api/jobs")[0]["canRecall"]
        req(admin, same_job, {}, status=404)
        recalled = req(user, same_job, {})
        assert recalled["id"] != job["id"] and recalled["name"] == job["name"]
        assert recalled["state"] == "draft" and recalled["count"] == 2 and recalled["office"]
        assert not recalled["pages"] and not recalled["copies"] and not recalled["printer"]
        assert len(req(user, "/api/jobs")) == 1
        assert req(user, "/api/preview/" + recalled["id"] + "?page=2") == second
        assert (files / (recalled["id"] + ".pdf")).read_bytes() == stem.with_suffix(".pdf").read_bytes()
        req(user, "/api/recall/" + recalled["id"], {}, status=409)
        req(admin, "/api/settings", {"printers": ["Test Queue"], "maxMB": 30, "paused": True})
        req(user, same_job, {}, status=409)
        req(admin, "/api/settings", {"printers": ["Test Queue"], "maxMB": 30, "paused": False})
        with closing(sqlite3.connect(data / "queue.db")) as database, database:
            (payload,) = database.execute("SELECT payload FROM jobs WHERE id = ?", (job["id"],)).fetchone()
            expired = json.loads(payload)
            expired["updated"] = int(time.time()) - 24 * 60 * 60 - 1
            database.execute("UPDATE jobs SET payload = ? WHERE id = ?", (json.dumps(expired), job["id"]))
        assert not req(user, "/api/jobs")[0]["canRecall"]
        req(user, same_job, {}, status=409)
        options["pages"] = "1"
        options["copies"] = 1
        assert req(user, "/api/submit/" + recalled["id"], options)["pages"] == [1]
        wait_for(lambda: any(item["id"] == recalled["id"] and item["state"] == "submitted"
                             for item in req(user, "/api/jobs")))
        print("History recall: owner only, separate draft, exact PDF reuse, no automatic submission and 24-hour expiry")
    except Exception:
        log = data / "server.log"
        if log.exists():
            print(log.read_text(encoding="utf-8"))
        raise
    finally:
        stop(proc)


if __name__ == "__main__":
    assert Path(os.environ["LANPRINT_SOFFICE"]).is_file()
    with tempfile.TemporaryDirectory(prefix="lanprint-office-") as directory:
        run(Path(sys.argv[1]).resolve(), Path(directory))

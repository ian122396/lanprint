"""Exercise personal access and text printing on an isolated -Test build."""
import http.cookiejar
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request

from pypdf import PdfReader


def test(exe, root):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    url = f"http://127.0.0.1:{port}"
    env = {**os.environ, "LANPRINT_SOFFICE": ""}
    process = subprocess.Popen([str(exe), "--quiet", "--port", str(port), "--data", str(root)], env=env)

    def client():
        return urllib.request.build_opener(
            urllib.request.ProxyHandler({}),
            urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()),
        )

    def request(browser, path, payload=None, expected=200):
        headers = {"X-LanPrint": "1", "Content-Type": "application/json"} if payload is not None else {}
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8") if payload is not None else None
        try:
            response = browser.open(urllib.request.Request(url + path, body, headers), timeout=35)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            data = response.read()
            assert response.code == expected, (path, response.code, expected, data[:260])
            return json.loads(data) if response.headers.get_content_type() == "application/json" else data

    def login(code, username="", expected=200):
        browser = client()
        request(browser, "/api/login", {"username": username, "code": code}, expected)
        return browser

    def visible(browser):
        return {p["name"] for p in request(browser, "/api/bootstrap")["printers"]}

    try:
        for attempt in range(30):
            try:
                request(client(), "/")
                break
            except OSError:
                if attempt == 29 or process.poll() is not None:
                    raise
                time.sleep(0.2)

        config = json.loads((root / "settings.json").read_text(encoding="utf-8"))
        admin = login(config["admin"])
        legacy = login(config["access"])
        first, second = "Test Queue", "Alternate Test Queue"
        for _ in range(50):
            if len(request(admin, "/api/settings")["installed"]) == 2:
                break
            time.sleep(0.15)
        request(admin, "/api/settings", {"maxMB": 30, "paused": False, "printers": [first, second]})
        assert visible(legacy) == {first, second}
        default_api = "/api/printers/set-default"
        request(client(), default_api, {"printer": first}, 401)
        request(legacy, default_api, {"printer": first}, 403)
        request(admin, default_api, expected=404)
        request(admin, default_api, {"printer": ""}, 400)
        request(admin, default_api, {"printer": "Unavailable Queue"}, 409)
        for _ in range(2):
            assert request(admin, default_api, {"printer": second.lower()}) == {"printer": second}
        assert visible(legacy) == {first, second}
        group_a, group_b = "a" * 32, "b" * 32
        pass_a, pass_b = "sample-account-1", "sample-account-2"
        edit = {
            "version": request(admin, "/api/access")["version"], "sharedCode": True,
            "groups": [{"id": group_a, "name": "第一组", "printers": [first]},
                       {"id": group_b, "name": "第二组", "printers": [second]}],
            "users": [{"name": "同学甲", "code": pass_a, "enabled": True, "groupIds": [group_a]},
                      {"name": "student-b", "code": pass_b, "enabled": True, "groupIds": [group_b]}],
        }
        policy = request(admin, "/api/access", edit)
        request(admin, "/api/access", edit, 409)
        persisted = (root / "settings.json").read_text(encoding="utf-8")
        assert pass_a not in persisted and pass_b not in persisted
        assert all("hash" not in user and "salt" not in user and "code" not in user for user in policy["users"])
        alice, bob = login(pass_a, "同学甲"), login(pass_b, "student-b")
        assert visible(alice) == {first} and visible(bob) == {second}
        request(alice, "/api/access", expected=403)
        request(alice, "/api/text", {"text": "    \n"}, 400)
        request(alice, "/api/text", {"text": "a" * 40001}, 413)

        lines = [f"    中文文本 {n}\t保留缩进" for n in range(1, 50)]
        lines.append("  long text " * 20)
        draft = request(alice, "/api/text", {"text": "\r\n".join(lines)})
        assert draft["state"] == "draft" and draft["count"] == 2 and draft["text"] and draft["pagePreview"], draft
        paths = root / "files"
        pdf_path = paths / (draft["id"] + ".pdf")
        pdf = PdfReader(pdf_path)
        assert len(pdf.pages) == 2 and 595 < pdf.pages[0].mediabox.width < 596
        assert not (paths / (draft["id"] + ".text")).exists()
        preview = "/api/preview/" + draft["id"]
        page1 = request(alice, preview)
        page2 = request(alice, preview + "?page=2")
        assert page1.startswith(b"\xff\xd8") and page2.startswith(b"\xff\xd8") and page1 != page2
        request(bob, preview, expected=404)
        request(admin, preview, expected=404)
        assert not request(alice, "/api/jobs")

        submit = "/api/submit/" + draft["id"]
        options = {"printer": second, "page": "2", "pages": "2", "copies": 1, "paper": "A4",
                   "color": "default", "duplex": "default"}
        request(alice, submit, options, 403)
        request(bob, submit, options, 404)
        policy["users"][0]["groupIds"] = [group_a, group_b]
        policy = request(admin, "/api/access", policy)
        assert visible(alice) == {first, second}
        policy["users"][0]["groupIds"] = [group_b]
        policy["sharedCode"] = False
        policy = request(admin, "/api/access", policy)
        request(legacy, "/api/bootstrap", expected=401)
        login(config["access"], expected=401)
        assert visible(alice) == {second}
        request(alice, submit, {**options, "printer": first}, 403)
        assert request(alice, submit, options)["pages"] == [2]
        for attempt in range(40):
            jobs = request(alice, "/api/jobs")
            if jobs and jobs[0]["state"] == "submitted":
                break
            time.sleep(0.2)
        assert jobs[0]["state"] == "submitted" and jobs[0]["canRecall"]
        assert not request(bob, "/api/jobs")

        policy["users"][0]["name"] = "student-a"
        policy["users"][0]["code"] = "new-example-code"
        policy = request(admin, "/api/access", policy)
        request(alice, "/api/bootstrap", expected=401)
        returning = login("new-example-code", "student-a")
        recalled = request(returning, "/api/recall/" + draft["id"], {})
        assert recalled["text"] and recalled["id"] != draft["id"] and recalled["count"] == 2
        assert (paths / (recalled["id"] + ".pdf")).read_bytes() == pdf_path.read_bytes()
        policy["users"][0]["enabled"] = False
        policy = request(admin, "/api/access", policy)
        request(returning, "/api/bootstrap", expected=401)
        policy["users"][0]["enabled"] = True
        request(admin, "/api/access", policy)
        request(returning, "/api/bootstrap", expected=401)
        assert visible(login("new-example-code", "student-a")) == {second}
        print("PASS: independent groups, server-side authorization, revocation, text-to-PDF, preview and history")
    finally:
        if process.poll() is None:
            process.terminate()
            process.wait(timeout=10)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="lanprint-access-text-") as directory:
        test(Path(sys.argv[1]).resolve(), Path(directory))

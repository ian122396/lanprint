#!/usr/bin/env python3
"""Low-concurrency IPv4 printer inventory. Requires Python 3.8+; no packages."""

import argparse
import csv
import http.client
import ipaddress
import math
import socket
import ssl
import struct
import time
from concurrent.futures import FIRST_COMPLETED, ThreadPoolExecutor, wait
from datetime import datetime
from pathlib import Path

IPP_PORT = 631
JETDIRECT_PORT = 9100
MAX_REPLY = 64 * 1024
IPP_PATHS = ("/ipp/print", "/ipp")
IPP_FIELDS = {
    "printer-name": "名称",
    "printer-make-and-model": "型号",
    "printer-uuid": "设备 UUID",
    "printer-dns-sd-name": "发现名称",
    "printer-state": "设备状态",
    "printer-state-reasons": "状态原因",
    "media-ready": "已就绪纸型",
}
COLUMNS = ("IP", "识别结果", "端口", "地址", *IPP_FIELDS.values(), "匹配", "备注")
STATES = {3: "idle", 4: "processing", 5: "stopped"}
LOCAL_BLOCKS = tuple(ipaddress.IPv4Network(s) for s in (
    "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16",
    "100.64.0.0/10", "127.0.0.0/8",
))

# Some devices use a self-signed certificate. This is discovery only and carries no credentials.
DISCOVERY_TLS = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
DISCOVERY_TLS.check_hostname = False
DISCOVERY_TLS.verify_mode = ssl.CERT_NONE


def host_ranges(inputs):
    ranges = []
    for value in inputs:
        if "/" not in value:
            value += "/32"
        network = ipaddress.IPv4Network(value, strict=False)
        if not any(network.subnet_of(block) for block in LOCAL_BLOCKS):
            raise ValueError(f"{network} 不在内网 IPv4 地址范围内")
        first, last = int(network.network_address), int(network.broadcast_address)
        if network.prefixlen < 31:
            first, last = first + 1, last - 1
        ranges.append((first, last))

    merged = []
    for first, last in sorted(ranges):
        if merged and first <= merged[-1][1] + 1:
            merged[-1] = (merged[-1][0], max(merged[-1][1], last))
        else:
            merged.append((first, last))
    return merged


def ipp_attribute(tag, name, value):
    key, data = name.encode("ascii"), value.encode("utf-8")
    return bytes((tag,)) + struct.pack(">H", len(key)) + key + struct.pack(">H", len(data)) + data


def ipp_request(uri):
    # IPP/1.1, Get-Printer-Attributes (0x000B), request ID 1, operation attributes.
    message = struct.pack(">BBHI", 1, 1, 0x000B, 1) + b"\x01"
    message += ipp_attribute(0x47, "attributes-charset", "utf-8")
    message += ipp_attribute(0x48, "attributes-natural-language", "en")
    message += ipp_attribute(0x45, "printer-uri", uri)
    for i, field in enumerate(IPP_FIELDS):
        message += ipp_attribute(0x44, "requested-attributes" if i == 0 else "", field)
    return message + b"\x03"


def parse_ipp(reply):
    if len(reply) < 9:
        return {}
    major, _, status, request_id = struct.unpack_from(">BBHI", reply)
    if major not in (1, 2) or status >= 0x0100 or request_id != 1:
        return {}

    result, pos, group, key = {}, 8, 0, ""
    while pos < len(reply):
        tag = reply[pos]
        pos += 1
        if tag == 0x03:
            return {key: "; ".join(values) for key, values in result.items()}
        if tag < 0x10:
            group, key = tag, ""
            continue
        if pos + 2 > len(reply):
            break
        length = struct.unpack_from(">H", reply, pos)[0]
        pos += 2
        if pos + length + 2 > len(reply):
            break
        if length:
            key = reply[pos:pos + length].decode("ascii", "replace")
        pos += length
        length = struct.unpack_from(">H", reply, pos)[0]
        pos += 2
        if pos + length > len(reply):
            break
        value = reply[pos:pos + length]
        pos += length
        if group != 0x04 or key not in IPP_FIELDS or tag < 0x20:
            continue
        if key == "printer-state" and tag == 0x23 and length == 4:
            number = int.from_bytes(value, "big")
            label = STATES.get(number, str(number))
        else:
            label = " ".join(value.decode("utf-8", "replace").split())[:240]
            label = "".join(ch for ch in label if ch.isprintable())
        if label:
            result.setdefault(IPP_FIELDS[key], []).append(label)
    return {}


def read_ipp_response(response, timeout):
    if response.status != 200 or response.headers.get_content_type() != "application/ipp":
        return {}
    reply = bytearray()
    end = time.monotonic() + timeout
    while len(reply) <= MAX_REPLY and time.monotonic() < end:
        chunk = response.read1(min(4096, MAX_REPLY + 1 - len(reply)))
        if not chunk:
            return parse_ipp(reply)
        reply.extend(chunk)
    return {}


def query_ipp(ip, tcp, secure, path, timeout):
    scheme = "ipps" if secure else "ipp"
    uri = f"{scheme}://{ip}:{IPP_PORT}{path}"
    connection = http.client.HTTPConnection(ip, IPP_PORT, timeout=timeout)
    try:
        connection.sock = DISCOVERY_TLS.wrap_socket(tcp, server_hostname=ip) if secure else tcp
        connection.request("POST", path, ipp_request(uri), {"Content-Type": "application/ipp", "Accept": "application/ipp"})
        with connection.getresponse() as response:
            return uri, read_ipp_response(response, timeout)
    finally:
        connection.close()


def probe(ip, timeout, paths, legacy):
    try:
        first_socket = socket.create_connection((ip, IPP_PORT), timeout=timeout)
    except OSError:
        first_socket = None
    if first_socket is not None:
        # Closed addresses only attempt one connection. For an open port, try IPPS and then IPP.
        for secure in (True, False):
            for index, path in enumerate(paths):
                try:
                    tcp = first_socket if secure and index == 0 else socket.create_connection((ip, IPP_PORT), timeout)
                    with tcp:
                        uri, attributes = query_ipp(ip, tcp, secure, path, timeout)
                    if attributes:
                        return {"IP": ip, "识别结果": "IPP 已确认", "端口": IPP_PORT, "地址": uri, **attributes}
                except (OSError, http.client.HTTPException, ValueError):
                    # The transport did not speak this protocol. Try the next transport.
                    break
    if legacy:
        try:
            with socket.create_connection((ip, JETDIRECT_PORT), timeout):
                return {"IP": ip, "识别结果": "旧式打印候选", "端口": JETDIRECT_PORT,
                        "备注": "仅建立 TCP 连接，未确定设备型号或协议"}
        except OSError:
            pass
    if first_socket is not None:
        return {"IP": ip, "识别结果": "IPP 端口开放", "端口": IPP_PORT,
                "备注": "未取得打印机属性；可能是路径不同、需要认证或使用其他协议"}
    return None


def csv_row(row):
    return {key: "'" + value if isinstance(value, str) and value.startswith(("=", "+", "-", "@")) else value
            for key, value in row.items()}


def scan(addresses, total, timeout, paths, legacy, workers, keywords, writer, file):
    scanned = matches = confirmed = candidates = 0
    last_report = time.monotonic()
    pool = ThreadPoolExecutor(max_workers=workers)
    pending = set()

    def enqueue():
        ip = next(addresses, None)
        if ip is not None:
            pending.add(pool.submit(probe, ip, timeout, paths, legacy))

    try:
        for _ in range(workers):
            enqueue()
        while pending:
            done, pending = wait(pending, timeout=1, return_when=FIRST_COMPLETED)
            for task in done:
                scanned += 1
                row = task.result()
                if row:
                    confirmed += row["识别结果"] == "IPP 已确认"
                    candidates += row["识别结果"] != "IPP 已确认"
                    values = " ".join(str(value) for value in row.values()).casefold()
                    hit = any(keyword in values for keyword in keywords)
                    if hit:
                        row["匹配"] = "是"
                        matches += 1
                    writer.writerow(csv_row(row))
                    file.flush()
                    marker = "[匹配]" if hit else "[发现]"
                    desc = row.get("型号") or row.get("名称") or ""
                    print(f"{marker} {row['IP']}:{row['端口']}  {row['识别结果']}  {desc}", flush=True)
                enqueue()
            if time.monotonic() - last_report >= 5:
                print(f"进度 {scanned}/{total}，确认 {confirmed}，候选 {candidates}", flush=True)
                last_report = time.monotonic()
    except KeyboardInterrupt:
        print(f"已中止，完成 {scanned}/{total} 个地址。已写入的结果仍可查看。", flush=True)
        return 130
    finally:
        for task in pending:
            task.cancel()
        pool.shutdown(wait=True)
    print(f"完成 {scanned}/{total}，确认 {confirmed}，候选 {candidates}，关键词匹配 {matches}")
    return 0


def main():
    parser = argparse.ArgumentParser(description="低并发发现内网 IPP/IPPS 打印机；扫描时不提交打印任务。")
    parser.add_argument("networks", nargs="+", metavar="网段", help="IPv4 网段或单个地址，可填多个")
    parser.add_argument("-w", "--workers", type=int, default=4, help="并发数 1–8，默认 4")
    parser.add_argument("-t", "--timeout", type=float, default=0.8, help="单次网络超时秒数，默认 0.8")
    parser.add_argument("--ipp-path", action="append", help="自定义 IPP 路径，可重复，默认 /ipp/print 和 /ipp")
    parser.add_argument("--legacy", action="store_true", help="额外检查 9100，仅记录可连接的旧设备候选")
    parser.add_argument("--find", action="append", default=[], help="突出显示 IP、UUID、型号等含此关键词的结果，可重复")
    parser.add_argument("-o", "--output", type=Path, help="CSV 路径，默认当前目录生成带时间的文件")
    args = parser.parse_args()

    if not 1 <= args.workers <= 8:
        parser.error("并发数必须为 1–8")
    if not math.isfinite(args.timeout) or not 0.1 <= args.timeout <= 15:
        parser.error("超时必须为 0.1–15 秒")
    paths = args.ipp_path or IPP_PATHS
    if any(not path.startswith("/") or path.startswith("//") or any(
            not 0x21 <= ord(ch) <= 0x7e for ch in path) for path in paths):
        parser.error("IPP 路径须以单个 / 开头且只含可见 ASCII 字符")
    try:
        ranges = host_ranges(args.networks)
    except ValueError as error:
        parser.error(str(error))
    total = sum(last - first + 1 for first, last in ranges)
    addresses = (str(ipaddress.IPv4Address(i)) for first, last in ranges for i in range(first, last + 1))
    output = args.output or Path(f"printer-scan-{datetime.now():%Y%m%d-%H%M%S}.csv")
    try:
        with output.open("x", encoding="utf-8-sig", newline="") as file:
            writer = csv.DictWriter(file, COLUMNS)
            writer.writeheader()
            file.flush()
            tests = "631 (IPP/IPPS)" + ("、9100 (旧设备候选)" if args.legacy else "")
            duration = total * args.timeout * (2 if args.legacy else 1) / args.workers
            print(f"扫描 {total} 个地址，并发 {args.workers}，端口 {tests}。结果：{output.resolve()}", flush=True)
            if duration > 60:
                print(f"若地址大多超时，预计约 {duration / 60:.0f} 分钟；可用 Ctrl+C 中止。", flush=True)
            return scan(addresses, total, args.timeout, paths, args.legacy, args.workers,
                        [k.strip().casefold() for k in args.find if k.strip()], writer, file)
    except OSError as error:
        parser.exit(1, f"CSV 写入失败：{error}\n")


if __name__ == "__main__":
    raise SystemExit(main())

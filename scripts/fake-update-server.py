#!/usr/bin/env python3
"""Local stand-in for the GitHub release API, to try the in-app updater without publishing anything.

Serves /repos/<owner>/<repo>/releases/latest plus the ZIP and SHA256SUMS.txt it lists. Run a Debug build of
Crimson with CRIMSON_UPDATE_API pointing at it; the Debug build installs into a scratch folder, never its own.

  python scripts/fake-update-server.py                       # serves the repo's Debug build as the update
  python scripts/fake-update-server.py --build-dir <publish> # serve another published Crimson folder
  python scripts/fake-update-server.py --bad-checksum        # exercises the verification failure

The zip's Crimson.exe really is installed (into the sandbox folder) and restarted, but it still reports its own
version, so the restarted test app keeps finding the announced one. Stop it when you are done.
"""
import argparse
import hashlib
import http.server
import json
import os
import re
import socketserver
import sys
import tempfile
import time
import zipfile

REPOSITORY = "Foxtrot47/Crimson"


def repo_root():
    return os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def next_patch_version():
    props = open(os.path.join(repo_root(), "Directory.Build.props"), encoding="utf-8").read()
    major, minor, patch = map(int, re.search(r"<Version>(\d+)\.(\d+)\.(\d+)</Version>", props).groups())
    return f"{major}.{minor}.{patch + 1}"


def default_build_dir():
    folder = os.path.join(repo_root(), "Crimson.WinUI", "bin", "x64", "Debug")
    for framework in sorted(os.listdir(folder)) if os.path.isdir(folder) else []:
        candidate = os.path.join(folder, framework, "win-x64")
        if os.path.isfile(os.path.join(candidate, "Crimson.exe")):
            return candidate
    return None


def build_archive(path, build_dir):
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as archive:
        for folder, _, files in os.walk(build_dir):
            for name in files:
                full = os.path.join(folder, name)
                archive.write(full, os.path.relpath(full, build_dir).replace(os.sep, "/"))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--port", type=int, default=8099)
    parser.add_argument("--version", default=next_patch_version(), help="version to announce (default: next patch)")
    parser.add_argument("--build-dir", help="Crimson folder to serve as the update (default: the repo's Debug build)")
    parser.add_argument("--speed", type=int, default=2048, help="download speed in KB/s, 0 for unlimited")
    parser.add_argument("--bad-checksum", action="store_true", help="publish a wrong SHA-256 for the archive")
    parser.add_argument("--notes", default="- Fake release for testing the in-app updater.\n- Nothing here is real.")
    args = parser.parse_args()

    if not re.fullmatch(r"\d+\.\d+\.\d+", args.version):
        sys.exit("--version must look like 1.2.3")
    build_dir = args.build_dir or default_build_dir()
    if not build_dir or not os.path.isfile(os.path.join(build_dir, "Crimson.exe")):
        sys.exit("No Crimson.exe to serve: build Crimson.WinUI in Debug first or pass --build-dir")

    work = tempfile.mkdtemp(prefix="crimson-fake-update-")
    archive_name = f"Crimson-{args.version}-win-x64.zip"
    archive_path = os.path.join(work, archive_name)
    build_archive(archive_path, build_dir)
    archive_size = os.path.getsize(archive_path)
    digest = hashlib.sha256(open(archive_path, "rb").read()).hexdigest()
    if args.bad_checksum:
        digest = "0" * 64
    checksums = f"{digest}  {archive_name}\n".encode("ascii")
    base = f"http://127.0.0.1:{args.port}"

    release = {
        "tag_name": args.version,
        "html_url": f"{base}/release",
        "body": args.notes,
        "draft": False,
        "prerelease": False,
        "assets": [
            {"name": archive_name, "size": archive_size, "browser_download_url": f"{base}/download/{archive_name}"},
            {"name": "SHA256SUMS.txt", "size": len(checksums), "browser_download_url": f"{base}/download/SHA256SUMS.txt"},
        ],
    }

    class Handler(http.server.BaseHTTPRequestHandler):
        def log_message(self, fmt, *a):
            print(f"{time.strftime('%H:%M:%S')} {self.command} {self.path} -> {a[1] if len(a) > 1 else ''}")

        def send_bytes(self, status, content_type, body):
            self.send_response(status)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            if self.path == f"/repos/{REPOSITORY}/releases/latest":
                return self.send_bytes(200, "application/json", json.dumps(release).encode())
            if self.path == "/release":
                return self.send_bytes(200, "text/plain; charset=utf-8", f"Fake release {args.version}\n\n{args.notes}\n".encode())
            if self.path == "/download/SHA256SUMS.txt":
                return self.send_bytes(200, "text/plain", checksums)
            if self.path == f"/download/{archive_name}":
                return self.stream_archive()
            self.send_bytes(404, "text/plain", b"not found")

        def stream_archive(self):
            self.send_response(200)
            self.send_header("Content-Type", "application/zip")
            self.send_header("Content-Length", str(archive_size))
            self.end_headers()
            chunk = 64 * 1024
            delay = chunk / (args.speed * 1024) if args.speed else 0
            try:
                with open(archive_path, "rb") as source:
                    while block := source.read(chunk):
                        self.wfile.write(block)
                        if delay:
                            time.sleep(delay)
            except (BrokenPipeError, ConnectionResetError):
                print("client cancelled the download")

    class Server(socketserver.ThreadingMixIn, http.server.HTTPServer):
        daemon_threads = True

    print(f"Fake release {args.version}: {archive_name} ({archive_size / 1048576:.1f} MiB) "
          f"from {build_dir}"
          f"{', bad checksum' if args.bad_checksum else ''}")
    print(f"\nRun a Debug build of Crimson with:\n  $env:CRIMSON_UPDATE_API = '{base}'\n"
          "  optional: $env:CRIMSON_UPDATE_INSTALL_DIR = '<scratch folder>'  (default: %TEMP%\\crimson-update-sandbox)\n")
    try:
        Server(("127.0.0.1", args.port), Handler).serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()

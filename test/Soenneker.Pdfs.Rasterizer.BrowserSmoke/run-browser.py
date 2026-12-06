"""Serve the published app on loopback and wait for its pixel comparison result."""
import functools
import http.server
import os
from pathlib import Path
import queue
import shutil
import subprocess
import sys
import tempfile
import threading

results = queue.Queue()


class Handler(http.server.SimpleHTTPRequestHandler):
    def do_POST(self):
        if self.path != "/result":
            self.send_error(404)
            return
        body = self.rfile.read(int(self.headers["Content-Length"])).decode()
        self.send_response(204)
        self.end_headers()
        results.put(body)

    def log_message(self, *args):
        pass


def main(webroot):
    chrome = os.environ.get("CHROME_BIN") or shutil.which("google-chrome") or shutil.which("chromium")
    if not chrome:
        chrome = str(Path(os.environ["ProgramFiles"]) / "Google/Chrome/Application/chrome.exe")
    handler = functools.partial(Handler, directory=webroot)
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), handler) as server, tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as profile:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            browser = subprocess.Popen([chrome, "--headless", "--disable-gpu", "--disable-extensions",
                                        "--no-first-run", "--user-data-dir=" + profile,
                                        f"http://127.0.0.1:{server.server_port}/"], stderr=subprocess.DEVNULL)
            try:
                result = results.get(timeout=240)
                print(result)
                if not result.startswith("PASS "):
                    raise SystemExit(1)
            finally:
                browser.terminate()
                browser.wait(timeout=15)
        finally:
            server.shutdown()


if __name__ == "__main__":
    main(sys.argv[1])

import http.server, subprocess, sys, threading
shell, script, assembly = sys.argv[1:]
class Proxy(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path != "http://fixture.androidvpnbridge.invalid/":
            self.send_error(400)
            return
        self.send_response(200)
        self.end_headers()
        self.wfile.write(b"per-process proxy")
    def log_message(self, *_): pass
with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Proxy) as proxy:
    thread=threading.Thread(target=proxy.serve_forever)
    thread.start()
    try:
        subprocess.run([shell, "-NoProfile", "-File", script, assembly, str(proxy.server_port)], check=True)
    finally:
        proxy.shutdown()
        thread.join()

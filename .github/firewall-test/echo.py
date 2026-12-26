#!/usr/bin/env python3
import base64, hashlib, json, sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    def log_message(self, *args): pass

    def handle(self):
        try: super().handle()
        except Exception: pass

    def _read_body(self):
        if "chunked" in self.headers.get("Transfer-Encoding", "").lower():
            total = 0
            while True:
                line = self.rfile.readline().strip()
                if not line: break
                size = int(line.split(b";")[0], 16)
                if size == 0:
                    while self.rfile.readline().strip(): pass
                    break
                remaining = size
                while remaining > 0:
                    data = self.rfile.read(min(remaining, 65536))
                    if not data: return total
                    remaining -= len(data); total += len(data)
                self.rfile.readline()
            return total
        remaining = int(self.headers.get("Content-Length") or 0)
        total = remaining
        while remaining > 0:
            data = self.rfile.read(min(remaining, 65536))
            if not data: break
            remaining -= len(data)
        return total - remaining

    def _answer(self):
        if self.command == "GET" and self.headers.get("Upgrade", "").lower() == "websocket":
            key = self.headers.get("Sec-WebSocket-Key", "")
            accept = base64.b64encode(hashlib.sha1((key + GUID).encode()).digest()).decode()
            self.wfile.write(("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n"
                              "Connection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n").encode())
            self.wfile.flush()
            self.close_connection = True
            while (data := self.connection.recv(65536)):
                self.connection.sendall(data)
            return
        length = self._read_body()
        headers = {name.lower(): value for name, value in self.headers.items()}
        body = json.dumps({"method": self.command, "path": self.path, "length": length, "headers": headers}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    do_GET = do_POST = do_PUT = do_PATCH = do_DELETE = _answer


class Server(ThreadingHTTPServer):
    def handle_error(self, request, client_address): pass


if __name__ == "__main__":
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 9000
    Server(("0.0.0.0", port), Handler).serve_forever()

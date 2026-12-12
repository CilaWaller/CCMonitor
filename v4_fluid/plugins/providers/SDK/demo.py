from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from datetime import datetime, timezone
import json
class Handler(BaseHTTPRequestHandler):
    def reply(self, status, data):
        payload=json.dumps(data).encode()
        self.send_response(status)
        self.send_header("Content-Type","application/json")
        self.send_header("Content-Length",str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)
    def do_POST(self):
        if self.path!="/session":
            return self.reply(404,{})
        self.reply(200,{"ticket":"local-example"})
    def do_GET(self):
        if self.path!="/usage": return self.reply(404,{})
        if self.headers.get("X-Demo-Session")!="local-example": return self.reply(401,{})
        t=datetime.now(timezone.utc)
        reset=datetime(t.year+(t.month==12),t.month%12+1,1,tzinfo=timezone.utc)
        self.reply(200,{"used":30,"limit":80,"resetMs":int(reset.timestamp()*1000)})
if __name__=="__main__":
    ThreadingHTTPServer(("127.0.0.1",18742),Handler).serve_forever()

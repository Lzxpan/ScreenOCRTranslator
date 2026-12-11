"""僅供本機預覽的靜態伺服器，支援HTML影片所需的單一HTTP Range。"""
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from functools import partial
from pathlib import Path
import re, sys

class Handler(SimpleHTTPRequestHandler):
    def send_head(self):
        self.remaining=None
        path=Path(self.translate_path(self.path))
        value=self.headers.get('Range')
        if not value or not path.is_file(): return super().send_head()
        size=path.stat().st_size
        match=re.fullmatch(r'bytes=(\d*)-(\d*)',value)
        start=end=-1
        if match and any(match.groups()):
            a,b=match.groups()
            start=int(a) if a else max(0,size-int(b))
            end=min(int(b),size-1) if a and b else size-1
        if not (0<=start<=end<size):
            self.send_response(416); self.send_header('Content-Range',f'bytes */{size}')
            self.send_header('Content-Length','0'); self.end_headers(); return None
        source=path.open('rb'); source.seek(start); self.remaining=end-start+1
        self.send_response(206)
        self.send_header('Content-Type',self.guess_type(str(path)))
        self.send_header('Accept-Ranges','bytes')
        self.send_header('Content-Range',f'bytes {start}-{end}/{size}')
        self.send_header('Content-Length',str(self.remaining)); self.end_headers()
        return source
    def copyfile(self,source,output):
        if self.remaining is None: return super().copyfile(source,output)
        while self.remaining:
            chunk=source.read(min(self.remaining,64*1024))
            if not chunk: break
            output.write(chunk); self.remaining-=len(chunk)

def check():
    import tempfile, threading, urllib.request, urllib.error
    with tempfile.TemporaryDirectory() as folder:
        Path(folder,'sample.txt').write_bytes(b'0123456789')
        with ThreadingHTTPServer(('127.0.0.1',0),partial(Handler,directory=folder)) as server:
            thread=threading.Thread(target=server.serve_forever,daemon=True); thread.start()
            url=f'http://127.0.0.1:{server.server_port}/sample.txt'
            for header,expected in [('bytes=2-5',b'2345'),('bytes=7-',b'789'),('bytes=-2',b'89')]:
                with urllib.request.urlopen(urllib.request.Request(url,headers={'Range':header})) as response:
                    assert response.status==206 and response.read()==expected
            try: urllib.request.urlopen(urllib.request.Request(url,headers={'Range':'bytes=12-15'}))
            except urllib.error.HTTPError as error: assert error.code==416
            else: raise AssertionError('Expected 416')
            assert urllib.request.urlopen(url).read()==b'0123456789'
            server.shutdown(); thread.join()
    print('PASS: full file, bounded range, open range, suffix range, invalid range')

if __name__=='__main__':
    if '--self-check' in sys.argv: check()
    else:
        port=int(sys.argv[1]) if len(sys.argv)>1 else 8893
        with ThreadingHTTPServer(('127.0.0.1',port),partial(Handler,directory=str(Path(__file__).resolve().parent))) as server:
            print(f'http://127.0.0.1:{port}/',flush=True)
            try: server.serve_forever()
            except KeyboardInterrupt: pass

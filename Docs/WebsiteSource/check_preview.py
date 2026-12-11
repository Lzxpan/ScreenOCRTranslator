"""檢查source-only離線預覽的相對連結，不要求未散布的私人媒體。"""
from pathlib import Path
from html.parser import HTMLParser
from urllib.parse import urlsplit, unquote
import sys

class Links(HTMLParser):
    def __init__(self): super().__init__(); self.refs=[]; self.ids=set()
    def handle_starttag(self, tag, attrs):
        values=dict(attrs)
        if values.get('id'): self.ids.add(values['id'])
        self.refs.extend(values[k] for k in ['href','src','poster'] if values.get(k))

root=Path(sys.argv[1]).resolve()
pages={}
for p in root.rglob('*.html'):
    parser=Links(); text=p.read_text(encoding='utf-8')
    assert '\ufffd' not in text, p
    parser.feed(text); pages[p]=parser
assert len(pages)>=16, 'Incomplete tutorial preview'
count=0
for p, parser in pages.items():
    for ref in parser.refs:
        url=urlsplit(ref)
        if url.scheme or url.netloc: continue
        target=(p.parent/unquote(url.path)).resolve() if url.path else p
        assert target.exists(), (p,ref)
        if url.fragment and target in pages:
            assert url.fragment in pages[target].ids, (p,ref)
        count+=1
print(f'PASS: {len(pages)} pages, {count} relative references')

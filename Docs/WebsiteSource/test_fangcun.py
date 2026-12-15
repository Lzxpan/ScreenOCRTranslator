"""Check a built source-only workshop, including the Fangcun launch links and assets."""
from hashlib import sha256
from html.parser import HTMLParser
import json
from pathlib import Path
import re
import sys
from urllib.parse import unquote, urlsplit

ROOT = Path(sys.argv[1]).resolve()
GAME = ROOT / 'games/fangcun'
PLAY = 'https://lzxpan.github.io/small-board-strategy/'
manifest = json.loads(Path(__file__).with_name('published-manifest.json').read_text(encoding='utf-8'))
optional = {ROOT / item['path'] for item in manifest['media']}


class Page(HTMLParser):
    def __init__(self, file):
        super().__init__()
        self.ids = set()
        self.refs = []
        self.file = file
        self.feed(file.read_text(encoding='utf-8'))
        self.close()

    def handle_starttag(self, tag, attrs):
        values = dict(attrs)
        if values.get('id'):
            name = values['id']
            if self.file.parent == GAME:
                assert name not in self.ids, (self.file, 'duplicate ID', name)
            self.ids.add(name)
        if tag == 'img' and self.file.parent == GAME:
            assert 'alt' in values, (self.file, values)
        self.refs.extend(values[k] for k in ['href', 'src', 'poster'] if values.get(k))


for item in manifest['files'] + manifest['media']:
    path = ROOT / item['path']
    if path in optional and not path.exists():
        continue
    assert path.is_file() and path.stat().st_size == item['bytes'], path
    assert sha256(path.read_bytes()).hexdigest().upper() == item['sha256'], path

pages = {path: Page(path) for path in ROOT.rglob('*.html')}
home = pages[ROOT / 'index.html']
intro = pages[GAME / 'index.html']
guide = pages[GAME / 'guide.html']
assert 'games' in home.ids
assert {'games/fangcun/index.html', 'games/fangcun/guide.html', '#games'} <= set(home.refs)
assert {'start', 'board', 'units', 'turn', 'air', 'combat', 'weather', 'win', 'road', 'online'} <= guide.ids
for page in (home, intro, guide):
    assert [r for r in page.refs if r.startswith(PLAY)] and all(
        r == PLAY for r in page.refs if r.startswith(PLAY)), page.file
for page in (intro, guide):
    assert {'../../index.html#games', 'index.html', 'guide.html'} <= set(page.refs)

checked, external_media = 0, set()
for path, page in pages.items():
    for ref in page.refs:
        url = urlsplit(ref)
        if url.scheme or url.netloc:
            continue
        target = (path.parent / unquote(url.path)).resolve() if url.path else path
        assert target.is_relative_to(ROOT), (path, ref)
        if target in optional and not target.exists() and path.parent != GAME:
            external_media.add(target)
            continue
        assert target.exists(), (path, ref)
        if url.fragment and target in pages:
            assert unquote(url.fragment) in pages[target].ids, (path, ref)
        checked += 1
for path in GAME.glob('*.css'):
    for ref in re.findall(r'url\(["\']?([^"\')]+)', path.read_text(encoding='utf-8')):
        assert (GAME / ref).is_file(), (path, ref)
        checked += 1
print(f'PASS: {len(pages)} pages, {checked} local references, 3 game entry points.')
print(f'{len(external_media)} separately hosted media files referenced but absent. Not verified.')

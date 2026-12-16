"""Check a built source-only workshop, including the game catalog entries."""
from hashlib import sha256
from html.parser import HTMLParser
import json
from pathlib import Path
import sys
from urllib.parse import unquote, urlsplit

ROOT = Path(sys.argv[1]).resolve()
PLAY = 'https://lzxpan.github.io/small-board-strategy/'
CATALOG = PLAY + 'games/'
manifest = json.loads(Path(__file__).with_name('published-manifest.json').read_text(encoding='utf-8'))
optional = {ROOT / item['path'] for item in manifest['media']}


class Page(HTMLParser):
    def __init__(self, file):
        super().__init__()
        self.ids = set()
        self.refs = []
        self.in_games = False
        self.game_links = []
        self.feed(file.read_text(encoding='utf-8'))
        self.close()

    def handle_starttag(self, tag, attrs):
        values = dict(attrs)
        if values.get('id'):
            self.ids.add(values['id'])
        if tag == 'section' and values.get('id') == 'games':
            self.in_games = True
        if self.in_games and tag == 'a':
            self.game_links.append(values)
        self.refs.extend(values[k] for k in ['href', 'src', 'poster'] if values.get(k))

    def handle_endtag(self, tag):
        if tag == 'section':
            self.in_games = False


for item in manifest['files'] + manifest['media']:
    path = ROOT / item['path']
    if path in optional and not path.exists():
        continue
    assert path.is_file() and path.stat().st_size == item['bytes'], path
    assert sha256(path.read_bytes()).hexdigest().upper() == item['sha256'], path

pages = {path: Page(path) for path in ROOT.rglob('*.html')}
home = pages[ROOT / 'index.html']
assert 'games' in home.ids
assert home.refs.count(CATALOG) == 3
play, catalog = home.game_links
assert play['href'] == PLAY and '方寸兵略' in play['aria-label']
assert play['target'] == '_blank' and 'noopener' in play['rel'].split()
assert catalog['href'] == CATALOG
assert home.refs.count(PLAY) == 1
assert not any('games/fangcun/' in ref for ref in home.refs)
assert not any(item['path'].startswith('games/fangcun/') for item in manifest['files'])

checked, external_media = 0, set()
for path, page in pages.items():
    for ref in page.refs:
        url = urlsplit(ref)
        if url.scheme or url.netloc:
            continue
        target = (path.parent / unquote(url.path)).resolve() if url.path else path
        assert target.is_relative_to(ROOT), (path, ref)
        if target in optional and not target.exists():
            external_media.add(target)
            continue
        assert target.exists(), (path, ref)
        if url.fragment and target in pages:
            assert unquote(url.fragment) in pages[target].ids, (path, ref)
        checked += 1
print(f'PASS: {len(pages)} pages, {checked} local references, 1 direct play link inside #games, 3 catalog links.')
print(f'{len(external_media)} separately hosted media files referenced but absent. Not verified.')

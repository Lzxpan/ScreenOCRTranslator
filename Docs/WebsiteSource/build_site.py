from pathlib import Path
import html, json, re, shutil, argparse, hashlib, sys
from content import CHAPTERS, VIDEO

parser=argparse.ArgumentParser(description='Build the static V3.3.3 tutorial without a web framework')
parser.add_argument('--output',type=Path,default=Path(r'C:\ScreenOCRTranslator\Works\交付版本\ScreenOCRTranslator-V3.3.3-正式交付-20261211'))
parser.add_argument('--personal-home',type=Path,default=Path(__file__).with_name('personal-home.html'))
parser.add_argument('--source-only',action='store_true',help='Explicit preview with no private images, video or binary downloads')
parser.add_argument('--published',action='store_true',help='Copy the current published pages without regenerating earlier templates')
parser.add_argument('--media-source',type=Path,help='Optional directory containing the published tutorial media at their original relative paths')
args=parser.parse_args();OUT=args.output
SITE=OUT/'Website'; HUB=SITE/'screenocrtranslator'; PAGES=HUB/'tutorials'
if args.media_source and not args.published:
    parser.error('--media-source requires --published')
if args.published:
    # 2026-12-12 Steve Peng：舊產生器會還原本機下載入口；現役頁面依發布清單複製，舊模式保留。
    if args.source_only or '--output' not in sys.argv:
        parser.error('--published requires an explicit --output and cannot be combined with --source-only')
    if SITE.exists() and any(SITE.iterdir()):
        parser.error('Choose a new or empty output Website directory')
    base=Path(__file__).resolve().parent
    manifest=json.loads((base/'published-manifest.json').read_text(encoding='utf-8'))
    groups=[(base/'published',manifest['files'])]
    if args.media_source:
        groups.append((args.media_source.resolve(),manifest['media']))
    copies=[]
    for source,items in groups:
        for item in items:
            relative=Path(item['path'])
            candidate=(source/relative).resolve()
            target=(SITE/relative).resolve()
            if relative.is_absolute() or '..' in relative.parts or not candidate.is_relative_to(source.resolve()) or not target.is_relative_to(SITE.resolve()):
                raise ValueError('Invalid manifest path')
            data=candidate.read_bytes()
            if len(data)!=item['bytes'] or hashlib.sha256(data).hexdigest().upper()!=item['sha256']:
                raise ValueError('File checksum mismatch: '+item['path'])
            copies.append((candidate,target))
    for source,target in copies:
        target.parent.mkdir(parents=True,exist_ok=True)
        shutil.copy2(source,target)
    print(json.dumps(dict(mode='published',files=len(copies),media_included=bool(args.media_source),root=str(SITE)),ensure_ascii=False))
    raise SystemExit(0)
ORIGINAL=args.personal_home
for p in [PAGES,HUB/'assets',HUB/'css',HUB/'js',HUB/'videos',SITE/'downloads',OUT/'Docs',OUT/'Video',OUT/'TutorialAssets']:
    p.mkdir(parents=True,exist_ok=True)
if Path(__file__).with_name('static').is_dir():
    shutil.copytree(Path(__file__).with_name('static'),HUB,dirs_exist_ok=True)
if Path(__file__).with_name('preview_server.py').is_file():
    shutil.copy2(Path(__file__).with_name('preview_server.py'),SITE/'preview_server.py')
E=html.escape
nav=''.join(f'<a href="{{prefix}}tutorials/{c["id"]}.html">{E(c["title"])}</a>' for c in CHAPTERS)

def shell(title,body,depth=0,slug='home'):
    pre='../' if depth else './'
    links=nav.replace('{prefix}',pre)
    return f'''<!doctype html><html lang="zh-Hant-TW"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>{E(title)}｜ScreenOCRTranslator V3.3.3</title><meta name="description" content="ScreenOCRTranslator V3.3.3繁體中文實際操作教學：手動、遊戲、自動、控制器、Reader、快取及中文修正。">
<link rel="icon" href="{pre}assets/favicon.svg" type="image/svg+xml"><link rel="stylesheet" href="{pre}css/site.css"><script defer src="{pre}js/search-data.js"></script><script defer src="{pre}js/site.js"></script></head>
<body id="top" data-depth="{depth}"><a class="skip" href="#content">跳到主要內容</a>
<header class="site-header"><a class="brand" href="{pre}../index.html"><span class="brand-mark" aria-hidden="true">W</span>工具與創作工作室</a>
<nav aria-label="主要導覽"><a href="{pre}index.html">產品首頁</a><a href="{pre}tutorials/quick-start.html">快速開始</a><a href="{pre}video.html">教學影片</a><a href="{pre}tutorials/downloads.html">下載</a></nav></header>
<p class="local-status">本機教學版本，尚未公開部署。</p>
<div class="docs-layout"><aside aria-label="教學目錄"><details class="contents" open><summary>完整操作教學</summary><nav>{links}</nav></details>
<label for="search">搜尋教學</label><input id="search" type="search" placeholder="例如：重新框選、XXX、額度" autocomplete="off"><div id="search-results" aria-live="polite"></div></aside>
<main id="content" tabindex="-1">{body}</main></div>
<footer><p>工具與創作工作室 · ScreenOCRTranslator V3.3.3</p><p>適用 ScreenOCRTranslator V3.3.3。遊戲畫面與商標屬各權利人所有。</p>
<a href="{pre}tutorials/faq.html">疑難排解</a> <a href="{pre}tutorials/downloads.html#privacy">資料與授權</a> <a href="#top" onclick="window.scrollTo(0,0);return false">回到頁首</a></footer>
<dialog id="image-dialog" aria-labelledby="image-title"><button class="dialog-close" type="button">關閉放大圖片</button><p id="image-title"></p><img alt=""><p>可用瀏覽器縮放查看細節；按 Escape 返回。</p></dialog></body></html>'''

def figure(name,title,desc,pre='../'):
    if args.source_only:return f'<figure class="notice"><figcaption>{E(title)}：實際圖片 {E(name)} 保留在本機素材包；此原始碼預覽不附遊戲畫面。</figcaption></figure>'
    return f'<figure><a class="zoom-image" href="{pre}assets/{name}" target="_blank" rel="noopener"><img src="{pre}assets/{name}" alt="{E(desc)}" loading="lazy"></a><figcaption>{E(title)}。{E(desc)} 點圖可放大。來源與版本見素材清單。</figcaption></figure>'

EXE='ScreenOCRTranslator-V3.3.3.exe'
HASH='83B5EAE70646589F3C7A17DF5ADD99903D8B1558327380B204897A7833B46A10'
for i,c in enumerate(CHAPTERS):
    body=f'<p class="breadcrumb"><a href="../index.html">ScreenOCRTranslator</a> / {E(c["title"])}</p><article><h1>{E(c["title"])}</h1><p class="lead">{E(c["lead"])}</p>'
    body+=figure(c['image'],c['title'],c['title']+'的V3.3.3實際畫面；依下列步驟操作。')
    body+='<h2>操作步驟</h2><ol class="steps">'+''.join('<li>'+E(s)+'</li>' for s in c['steps'])+'</ol>'
    body+=f'<h2>正常會看到什麼</h2><p>{E(c["normal"])}</p><h2>遇到問題</h2><p>{E(c["error"])}</p><div class="notice"><h2>使用前確認</h2><p>{E(c["note"])}</p></div>'
    if c['id']=='manual':body+=figure('manual-inplace.png','原位譯文','真實拖曳框選取得的原位結果；不是生成的產品介面。')
    if c['id']=='regions':body+=figure('region-guide.png','完整範圍與不理想範圍','在同一張真實遊戲截圖副本標註完整面板及裁缺示意；紅色範圍是說明，沒有實際送出該裁缺影像。')
    if c['id']=='automatic':body+=figure('battle-reader.png','有限戰鬥翻譯','V3.3.3實際遊戲與Reader；快速訊息仍可能晚到或漏翻。')
    if c['id']=='cache-history':body+=figure('xxx-template.png','XXX模板','實際Reader中的XXX模板；XXX不是當前傷害數值。')
    if c['id']=='glossary':body+=figure('chinese-result.png','中文修正後','實際儲存後的人工修正版；原始API譯文另保留。')
    if c['id']=='downloads':
        body+=f'''<h2>本機交付檔案</h2><p class="actions"><a class="button" href="../../downloads/{EXE}" download>下載 V3.3.3 EXE</a><a class="button secondary" href="../../downloads/ScreenOCRTranslator-V3.3.3-source.zip" download>產品維護來源 ZIP</a><a class="button secondary" href="../manual.html">完整操作手冊</a></p><p>檔案版本 3.3.3.0 · Windows x64 · 原已驗收EXE</p><p class="hash">SHA-256：{HASH}</p>
<h2>2026/12/11採用紀錄</h2><p>使用者實際自然遊玩回饋為9項正常、1項可接受、0項失敗。這不是全部遊戲訊息的完整辨識成功率。V3.3.3修正快取呈現、未呈現同文恢復及5px同框歸屬，保留既有手動、控制器、中文修正與Reader。</p>
<h2 id="privacy">資料與授權</h2><p>下載包不含API Key、私人歷史、ROM或正式遊戲存檔。影像會傳給你啟用的翻譯服務，送出前避免框入私人內容。金鑰使用Windows帳戶的DPAPI保護。對外源碼授權、部分模型散布來源與遊戲素材權利仍待確認；本機教學完成不等於已取得公開散布權利。</p><p><a href="../../downloads/third-party-notices.html">第三方授權與發布前待確認事項</a></p>'''
    body+='</article><nav class="page-turn" aria-label="章節前後">'
    if i:body+=f'<a href="{CHAPTERS[i-1]["id"]}.html">前一章：{E(CHAPTERS[i-1]["title"])}</a>'
    if i+1<len(CHAPTERS):body+=f'<a href="{CHAPTERS[i+1]["id"]}.html">下一章：{E(CHAPTERS[i+1]["title"])}</a>'
    body+='</nav>'
    (PAGES/(c['id']+'.html')).write_text(shell(c['title'],body,1,c['id']),encoding='utf-8')

hero='''<section class="product-hero"><div><h1>ScreenOCRTranslator 使用教學</h1><p class="lead">文章用快捷鍵框選；遊戲先存好對話區域。翻譯完成後，在原位置或遊戲旁邊閱讀中文。</p><div class="actions"><a class="button" href="tutorials/quick-start.html">第一次使用</a><a class="button secondary" href="video.html">觀看教學影片</a></div><p class="quiet">V3.3.3 · Windows 64位元 · 需自行設定翻譯服務</p></div></section>'''
hero+=figure('hero-game-reader.png','遊戲對話與中文譯文','V3.3.3實際操作：左邊是遊戲，右邊是閱讀窗。','./')
hero+='''<section><h2>選擇使用方式</h2><div class="entry-links"><a href="tutorials/manual.html"><strong>翻譯文章或網頁</strong><span>確認快捷鍵，拖曳框選，原位閱讀。</span></a><a href="tutorials/games.html"><strong>翻譯遊戲對話</strong><span>建立遊戲、綁定視窗，保存完整區域。</span></a><a href="tutorials/controller.html"><strong>設定控制器</strong><span>設定控制器，隨時切區與人工補救。</span></a></div></section>
<section><h2>手動翻譯與遊戲翻譯</h2><p>手動框選的譯文可以貼回原處。遊戲記憶區域的譯文顯示在外部閱讀窗；自動漏翻時，可用按鍵補翻。</p><img class="flow" src="assets/operation-flow.svg" alt="全手動拖曳框選經快取或API後依顯示選項呈現；遊戲記憶區域經自動或人工擷取、快取或API後顯示Reader。"></section>
<section><h2>完整教學</h2><ul class="chapter-index">'''+''.join(f'<li><a href="tutorials/{c["id"]}.html">{E(c["title"])}</a><p>{E(c["lead"])}</p></li>' for c in CHAPTERS)+'''</ul></section><section class="notice"><h2>使用限制</h2><p>翻譯速度受服務回覆時間影響，換得太快的戰鬥訊息可能漏翻。看到 XXX 時，請以遊戲畫面上的數字為準。遊戲最小化或來源失效時，監看可能暫停。</p><a href="tutorials/faq.html">查看常見問題</a></section>'''
(HUB/'index.html').write_text(shell('ScreenOCRTranslator 使用教學',hero),encoding='utf-8')

video='''<h1>完整操作教學影片</h1><p class="lead">示範首次設定、手動框選、遊戲翻譯及中文修正。使用 V3.3.3 實際畫面，搭配中文旁白與繁體中文字幕。</p><video id="tutorial-video" controls preload="metadata" poster="assets/video-cover.png" playsinline><source src="videos/tutorial.mp4" type="video/mp4"><track kind="subtitles" label="繁體中文" srclang="zh-TW" src="videos/tutorial.vtt">瀏覽器無法播放時，請下載MP4。</video><p>影片包含內嵌字幕；file://下外掛字幕受瀏覽器限制時，仍可看畫面字幕或下方文字稿。1080p是合成輸出尺寸，部分原錄影為5fps或低於1080p，不把放大稱為原生高解析錄影。</p><div class="actions"><a class="button" href="videos/tutorial.mp4" download>下載完整MP4</a><a href="videos/tutorial.srt" download>下載SRT字幕</a><a href="transcript.html">完整文字稿</a></div><h2>章節</h2><ol id="video-chapters" class="steps">'''
timeline_path=OUT/'TutorialAssets/VideoProject/timeline.json'
timeline=json.loads(timeline_path.read_text(encoding='utf-8-sig'))['chapters'] if timeline_path.exists() else []
for n,(cid,title,topic,narration) in enumerate(VIDEO):
    ch=next((c for c in timeline if c['id']==cid),None);time=ch['start'] if ch else 0
    label=f'{int(time)//60:02}:{int(time)%60:02}'
    video+=f'<li><button class="chapter-jump" data-time="{time:.3f}" data-chapter="{cid}">{label}　{E(title)}</button> <a href="tutorials/{topic}.html">閱讀步驟</a></li>'
video+='</ol><p>可依章節跳到需要的操作。畫面字幕不依賴網路。</p>'
(HUB/'video.html').write_text(shell('教學影片',video),encoding='utf-8')

trans='<h1>教學影片文字稿</h1><p class="lead">旁白文字與對應操作；可搭配影片字幕閱讀。</p>'
for cid,title,topic,paragraphs in VIDEO:
    trans+=f'<section id="{cid}"><h2>{E(title)}</h2>'+''.join(f'<p>{E(p)}</p>' for p in paragraphs)+f'<a href="tutorials/{topic}.html">查看這段操作步驟</a></section>'
(HUB/'transcript.html').write_text(shell('影片完整文字稿',trans),encoding='utf-8')

manual='<h1>ScreenOCRTranslator V3.3.3 完整操作手冊</h1><p class="lead">可離線閱讀，也可以用瀏覽器列印或另存 PDF。適用 V3.3.3。</p><p><button type="button" onclick="window.print()">列印手冊／存成PDF</button></p>'
md=['# ScreenOCRTranslator V3.3.3 操作手冊\n','適用版本：3.3.3.0。快捷鍵依操作設定為準；有限自動不保證每則即時。\n']
for c in CHAPTERS:
    manual+=f'<section id="{c["id"]}"><h2>{E(c["title"])}</h2><p>{E(c["lead"])}</p>'+figure(c['image'],c['title'],c['title']+'的實際操作畫面。','./')+'<ol>'+''.join(f'<li>{E(s)}</li>' for s in c['steps'])+f'</ol><p><strong>正常結果：</strong>{E(c["normal"])}</p><p><strong>遇到問題：</strong>{E(c["error"])}</p><p>{E(c["note"])}</p><a href="tutorials/{c["id"]}.html">查看本章實際圖片</a></section>'
    md+=['\n## '+c['title']+'\n',c['lead']+'\n']+[f'{i+1}. {s}\n' for i,s in enumerate(c['steps'])]+['\n正常結果：'+c['normal']+'\n','\n遇到問題：'+c['error']+'\n','\n'+c['note']+'\n']
(HUB/'manual.html').write_text(shell('完整操作手冊',manual),encoding='utf-8')
(OUT/'Docs/操作手冊.md').write_text('\n'.join(md),encoding='utf-8')
(OUT/'Docs/操作手冊.html').write_text('<!doctype html><meta charset="utf-8"><title>操作手冊入口</title><p><a href="../Website/screenocrtranslator/manual.html">開啟完整操作手冊（含圖片教學連結）</a></p>',encoding='utf-8')

original=ORIGINAL.read_text(encoding='utf-8')
pattern=r'<div class="empty-tools">.*?</div>\s*</section>'
replacement='<div class="empty-tools"><span class="empty-icon" aria-hidden="true">'+'''<svg viewBox="0 0 32 32"><rect x="3" y="5" width="26" height="19" rx="2"/><path d="M10 28h12M16 24v4M8 12h7M11 9v3c0 5-3 7-4 7M13 15l3 4M21 11l-3 8M21 11l3 8M19 16h4"/></svg>'''+ '</span><div><h3>ScreenOCRTranslator V3.3.3</h3><p>文章框選與遊戲翻譯工具。提供操作教學、影片與下載。</p><p><a href="screenocrtranslator/index.html" style="color:var(--lime);text-decoration:underline">產品與操作教學</a>　<a href="screenocrtranslator/video.html" style="color:var(--lime);text-decoration:underline">教學影片</a></p></div><span class="status">本機預覽</span></div></section>'
new,n=re.subn(pattern,replacement,original,count=1,flags=re.S)
if n!=1:raise RuntimeError('Personal-site integration anchor changed; no overwrite')
new=new.replace('</head>','<link rel="icon" href="screenocrtranslator/assets/favicon.svg" type="image/svg+xml"></head>',1)
(SITE/'index.html').write_text(new,encoding='utf-8')

search=[dict(title=c['title'],url='tutorials/'+c['id']+'.html',text=' '.join([c['lead'],*c['steps'],c['normal'],c['error'],c['note']])) for c in CHAPTERS]
(HUB/'js/search-data.js').write_text('window.SEARCH_DATA='+json.dumps(search,ensure_ascii=False)+';\n',encoding='utf-8')
if args.source_only:
    # 公開原始碼沒有擅自散布私人素材；以明確文字取代缺檔，不假造產品畫面。
    for path in SITE.rglob('*.html'):
        text=path.read_text(encoding='utf-8')
        text=text.replace('本機教學版本，尚未公開部署。','原始碼預覽；實際截圖、影片及下載檔保留於完整本機交付包。')
        text=re.sub(r'<video\b.*?</video>','<div class="notice"><p>完整教學影片保留在本機交付包。本公開原始碼預覽提供文字稿與操作步驟。</p></div>',text,flags=re.S)
        text=re.sub(r'<img[^>]+(?:hero-game-reader|operation-flow)[^>]*>','',text)
        text=re.sub(r'<a\b[^>]+(?:href="[^"]*(?:downloads/|videos/))[^>]*>(.*?)</a>',r'<span>\1（本機交付）</span>',text,flags=re.S)
        text=re.sub(r'<button class="chapter-jump"[^>]*>(.*?)</button>',r'<span>\1</span>',text)
        path.write_text(text,encoding='utf-8')
    assets=HUB/'assets';assets.mkdir(exist_ok=True)
    (assets/'favicon.svg').write_text('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="12" fill="#d7ef70"/><text x="32" y="45" text-anchor="middle" font-size="44">W</text></svg>',encoding='utf-8')
print(json.dumps(dict(pages=len(list(SITE.rglob('*.html'))),chapters=len(CHAPTERS),root=str(SITE)),ensure_ascii=False))

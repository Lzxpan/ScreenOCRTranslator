# ScreenOCRTranslator 教學網站

[開啟網站](https://tools-creative-workshop.lzxpan.chatgpt.site/)

`published/` 保存目前線上的 HTML、CSS、JavaScript、字幕、流程圖及授權文字。對應 Sites 第6版，來源 commit 為 `4febfd4fa2db3fd438aa17d4e2bdf821a8c6d367`。

首頁可直接下載 V3.3.3 EXE、完整來源 ZIP，或開啟教學影片。下載頁保留版本、檔案大小及 SHA-256；完整來源包使用 GitHub Release 的具名附件，與 GitHub 自動產生的 Source code ZIP 不同。

## 取得現行頁面

在這個資料夾執行，輸出位置請選新的資料夾：

```powershell
python build_site.py --published --output C:\ScreenOCR-Website-Current
```

頁面會放在 `C:\ScreenOCR-Website-Current\Website`。這個指令只複製清單內的現行檔案，並核對 SHA-256，不重新套用舊版版型。

## 補上教學圖片與影片

這個來源目錄不包含原始測試影片、私人 Log、憑證、截圖及大型影片。網站已公開的22張教學圖片、1張貼圖預覽與1部成片另列在 `published-manifest.json`，包含相對路徑、公開網址、大小及 SHA-256。

若已備妥網站的公開教學素材，使用另一個新的輸出資料夾：

```powershell
python build_site.py --published --output C:\ScreenOCR-Website-Full --media-source C:\ScreenOCR-Public-Media
python check_preview.py C:\ScreenOCR-Website-Full\Website
```

`--media-source` 指向的資料夾需保留清單中的相對路徑，例如 `screenocrtranslator\videos\tutorial.mp4`。只複製列出的公開素材，雜湊不符時停止；不會掃描或收集其他檔案。

素材齊全後，可直接開啟 `Website\index.html`，或在該資料夾執行 `python -m http.server 8893 --bind 127.0.0.1`。沒有素材時，文字與下載連結仍可查看，圖片及影片不會完整顯示；可直接到線上網站閱讀。

## 修改與發布

修改現役網站時以 `published/` 為準，並更新清單中受影響檔案的大小與 SHA-256。發布前檢查首頁入口、下載頁、影片、相對連結，以及桌面與手機版面。

`content.py`、`personal-home.html`、`static/` 及產生器的原有模式保留較早的教學產生方式；它們不代表目前線上內容。不要用舊模式的輸出覆蓋現役網站。

這份來源不含部署憑證或個人帳號設定。同步 GitHub 不會自動發布到 Sites；網站更新需另行完成部署。

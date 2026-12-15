# 工具與創作工作室網站

[開啟網站](https://tools-creative-workshop.lzxpan.chatgpt.site/)

`published/` 保存首頁、ScreenOCRTranslator 教學、《方寸兵略》遊戲介紹與玩法教學。來源 commit 與素材雜湊記錄於 `published-manifest.json`。其中 `sites_version` 和 `sites_source_commit` 指向上次核對的 Sites 來源。`pending_sites_changes` 標示尚待發布到原站的變動。發布後核對原站內容，更新來源版本、commit 和雜湊，再移除已發布的項目。

首頁可直接下載 EXE、完整來源 ZIP，或在相鄰入口選擇圖文教學與教學影片。圖文教學有獨立目錄、分章步驟、可放大的截圖及完整手冊。版本集中在版本歷程，下載資訊保留檔案大小及 SHA-256；完整來源包使用 GitHub Release 的具名附件，與 GitHub 自動產生的 Source code ZIP 不同。

## 遊戲區與《方寸兵略》

首頁的 `#games` 連到 [遊戲介紹](published/games/fangcun/index.html) 與 [玩法教學](published/games/fangcun/guide.html)。遊玩入口均連到 [遊戲主選單](https://lzxpan.github.io/small-board-strategy/)，保留原遊戲網址與瀏覽器儲存空間。遊戲本體由原專案維護。

圖文與數值依據 [v0.1.27 遊戲來源](https://github.com/Lzxpan/small-board-strategy/tree/61579403c88af5b282d4e2690b7fb6fb2a6bfed2)。`games/fangcun/art/` 內含原遊戲角色、山水、字型與授權，以及同版本本機 Chromium 的實戰截圖，均隨網站來源一起複製。規則有改動時需核對教學的棋形分、首關任務、技能、天時與勝負條件。

更新原 Sites 專案時，先確認最新首頁。若有更新，保留其他作品，只合併首頁的遊戲分類項目與 `#games` 區段（含遊戲專用樣式引用），加入 `games/fangcun/`。保留原站獨立保存的貼圖、教學影片和圖片。未帶媒體的來源預覽不能整站覆蓋原站。

## 取得現行頁面

在這個資料夾執行，輸出位置請選新的資料夾：

```powershell
python build_site.py --published --output C:\ScreenOCR-Website-Current
```

頁面會放在 `C:\ScreenOCR-Website-Current\Website`。這個指令只複製清單內的現行檔案，並核對 SHA-256，不重新套用舊版版型。

可先測試建置結果中的遊戲連結、錨點、圖片、字型與雜湊。此檢查將另存的公開媒體列為待驗。取得全部媒體後再做下方的完整檢查。

```powershell
python test_fangcun.py C:\ScreenOCR-Website-Current\Website
```

## 補上教學圖片與影片

這個來源目錄不包含原始測試影片、私人 Log、憑證及大型媒體。公開教學圖片、貼圖預覽及成片另列在 `published-manifest.json`，包含相對路徑、公開網址、大小及 SHA-256。新增步驟截圖時更新清單即可，不需要在說明裡重複維護圖片數量。

若已備妥網站的公開教學素材，使用另一個新的輸出資料夾：

```powershell
python build_site.py --published --output C:\ScreenOCR-Website-Full --media-source C:\ScreenOCR-Public-Media
python check_preview.py C:\ScreenOCR-Website-Full\Website
```

`--media-source` 指向的資料夾需保留清單中的相對路徑，例如 `screenocrtranslator\videos\tutorial.mp4`。只複製列出的公開素材，雜湊不符時停止；不會掃描或收集其他檔案。

素材齊全後，可直接開啟 `Website\index.html`，或在該資料夾執行 `python -m http.server 8893 --bind 127.0.0.1`。沒有素材時，文字與下載連結仍可查看，圖片及影片不會完整顯示；可直接到線上網站閱讀。

## 修改與發布

首頁與下載頁分開顯示程式、完整來源 ZIP 的下載次數。數字取自 GitHub 公開統計，對應兩個下載按鈕目前連結的檔案，包含直接從 GitHub 下載的次數；不合計舊版，也不代表不同使用者人數。重複下載會累計，瀏覽或重新整理網頁不會加一。

瀏覽器暫存統計五分鐘；讀取失敗時顯示「暫時無法讀取」，下載按鈕仍可使用。不需 API Key，也不傳送使用者身分資料。變更下載檔案連結後，程式會讀取對應檔案的統計。

修改計數程式後，在這個資料夾執行：

```powershell
node test_download_counter.cjs published/screenocrtranslator/js/download-counter.js
```

修改現役網站時以 `published/` 為準，並更新清單中受影響檔案的大小與 SHA-256。發布前檢查首頁入口、下載頁、影片、相對連結，以及桌面與手機版面。

`content.py`、`personal-home.html`、`static/` 及產生器的原有模式保留較早的教學產生方式；它們不代表目前線上內容。不要用舊模式的輸出覆蓋現役網站。

這份來源不含部署憑證或個人帳號設定。同步 GitHub 不會自動發布到 Sites；網站更新需另行完成部署。

# 個人網站教學原始碼

整合目標：https://tools-creative-workshop.lzxpan.chatgpt.site 。既有首頁來源與風格保留，增加ScreenOCRTranslator V3.3.3入口、12章操作教學、影片／文字稿／完整手冊。此提交沒有部署該網站。

用Python標準函式庫生成可離線開啟的原始碼預覽：

```powershell
python build_site.py --output C:\ScreenOCR-Website-Preview --source-only
```

開啟輸出Website/index.html。或在Website執行`python -m http.server 8893 --bind 127.0.0.1`。不需npm、資料庫、登入或CDN。程式預設使用相對路徑，可部署靜態服務與子路徑。

`content.py`保存操作文字與旁白；`build_site.py`生成HTML、手冊與搜尋資料；`static`保存CSS、互動JS及流程圖。素材檔名與用途見assets-manifest.json。原始碼預覽明確用文字說明未附的截圖／影片／下載，不偽造產品畫面，也不產生失效的下載按鈕。

完整本機網站另有22張真實圖片、約12分鐘1080p合成教學、台灣中文本機旁白、繁體中文字幕及真正下載檔。遊戲原圖、影片與二進位未隨本次GitHub更新公開。完整媒體與產品散布核對完成並獲使用者發布確認後，將相符檔案放回assets、videos及downloads，再使用非source-only模式生成正式頁面。

Cloudflare靜態資源目前單檔25MiB；EXE、完整來源ZIP、完整影片超過上限，需另決定大檔下載位置。不要盲目將完整本機包部署。GitHub原始碼合併不等於個人網站／影片公開。

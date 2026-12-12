# ScreenOCRTranslator

框選文章、網頁或遊戲畫面，取得繁體中文譯文。遊戲可保存對話與戰鬥區域，搭配自動翻譯或控制器補翻。

**[下載 Windows EXE](https://github.com/Lzxpan/ScreenOCRTranslator/releases/download/v3.3.4/ScreenOCRTranslator-V3.3.4.exe)** · **[下載完整來源 ZIP](https://github.com/Lzxpan/ScreenOCRTranslator/releases/download/v3.3.4/ScreenOCRTranslator-V3.3.4-source.zip)** · **[觀看教學影片](https://tools-creative-workshop.lzxpan.chatgpt.site/screenocrtranslator/video)**

[圖文教學](https://tools-creative-workshop.lzxpan.chatgpt.site/screenocrtranslator/guide) · [教學首頁](https://tools-creative-workshop.lzxpan.chatgpt.site/screenocrtranslator/) · [版本歷程](https://tools-creative-workshop.lzxpan.chatgpt.site/screenocrtranslator/tutorials/downloads#version-history)

Windows 64 位元單檔程式，下載後直接啟動。請自行設定翻譯服務與 API Key。程式不設每日請求上限，實際額度及費用依供應商帳戶為準。

## 核對下載檔

Windows EXE 的 SHA-256：

```text
E9ADE329A1E10DFF93640A75F286EBDBC3BF1D9D6AE57E35739525CB5ACC9EBD
```

完整來源 ZIP 的 SHA-256：

```text
94AB0E7CF5F456D61EBEA6A4B86FDFA4F5D84EA9555DF2A8194BBCD96AEE3B80
```

[下載 SHA256SUMS.txt](https://github.com/Lzxpan/ScreenOCRTranslator/releases/download/v3.3.4/SHA256SUMS.txt)。完整來源 ZIP 含建置所需模型與執行資源；GitHub 自動產生的 Source code 壓縮檔未包含相同資源。

## 使用與資料

- 全手動框選可將譯文貼回原位置；遊戲記憶區域使用外部 Reader。
- 已取得的譯文可使用快取回用，也可修正中文用字。
- 戰鬥自動翻譯為有限支援，快速訊息可能漏翻，API 也可能延遲。XXX 是省略的動態數值，請查看遊戲原畫確認數字。
- 下載檔不含作者的 API Key、加密憑證、私人 Log、翻譯歷史、ROM 或遊戲存檔。金鑰從本機 Windows 帳戶的 DPAPI 加密檔讀取。

## 維護來源

- [產品來源與建置](Works/ScreenOCRTranslator-V3.3.4/README.md)
- [教學網站原始碼](Docs/WebsiteSource/README.md)
- [個人網站](https://tools-creative-workshop.lzxpan.chatgpt.site/)

根目錄保留的舊專案供歷史維護，現行產品請使用上述來源入口。第三方資源依各自授權文件使用。

## 版本歷程

- **V3.3.4 · 2026/12/12**：取消程式每日 API 次數限制；用量集中到既有視窗。標題移除測試字樣，修正不易理解的提示文字。程式及完整來源檔名分別為 `ScreenOCRTranslator-V3.3.4.exe`、`ScreenOCRTranslator-V3.3.4-source.zip`。
- **V3.3.3 · 2026/12/11 採用**：對話、快取呈現、控制器操作與 Reader 已獲使用者實際遊玩接受。[原版交付與回退](https://github.com/Lzxpan/ScreenOCRTranslator/releases/tag/v3.3.3)。

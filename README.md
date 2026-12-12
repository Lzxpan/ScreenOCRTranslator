# ScreenOCRTranslator V3.3.3

框選文章或遊戲畫面，取得繁體中文譯文。遊戲可保存對話與戰鬥區域，搭配自動翻譯或控制器操作。

**Windows x64 · 檔案版本 3.3.3.0**

**[下載程式（EXE）](https://github.com/Lzxpan/ScreenOCRTranslator/releases/download/v3.3.3/ScreenOCRTranslator-V3.3.3.exe)** · **[下載完整來源 ZIP](https://github.com/Lzxpan/ScreenOCRTranslator/releases/download/v3.3.3/ScreenOCRTranslator-V3.3.3-source.zip)** · **[觀看教學影片](https://tools-creative-workshop.lzxpan.chatgpt.site/screenocrtranslator/video)**

[完整操作教學](https://tools-creative-workshop.lzxpan.chatgpt.site/screenocrtranslator/) · [版本說明](https://github.com/Lzxpan/ScreenOCRTranslator/releases/tag/v3.3.3)

## SHA-256

程式：`ScreenOCRTranslator-V3.3.3.exe`

```text
83B5EAE70646589F3C7A17DF5ADD99903D8B1558327380B204897A7833B46A10
```

完整來源：`ScreenOCRTranslator-V3.3.3-source.zip`

```text
8C470EF83AEA6400FE560C1740674AF57348CDFB7C51FDC0C245B019826D1535
```

[下載 SHA256SUMS.txt](https://github.com/Lzxpan/ScreenOCRTranslator/releases/download/v3.3.3/SHA256SUMS.txt)。完整來源 ZIP 包含建置所需的模型與執行資源，請下載上方具名附件；GitHub 自動產生的「Source code」壓縮檔不包含相同資源。

## 原始碼與教學

- [V3.3.3維護來源與建置限制](Works/ScreenOCRTranslator-V3.3.3/README.md)
- [個人網站繁體中文教學原始碼](Docs/WebsiteSource/README.md)
- [個人網站](https://tools-creative-workshop.lzxpan.chatgpt.site/)

已具備全手動框選與原位呈現、記憶區域、對話自動、有限戰鬥、控制器補救、Reader、L1/L2/L3、中文修正及永久歷史。快速訊息可能漏翻，API可能延遲，XXX不是當前數字。這不是100%自動漢化工具。

程式維護來源位於 `Works/ScreenOCRTranslator-V3.3.3`，現行網站來源位於 `Docs/WebsiteSource/published`。已驗收EXE及包含必要模型與執行資源的完整來源ZIP放在上方Release。私人Log、API憑證、翻譯歷史與原始測試影片不包含在網站來源中；第三方資源仍依各自授權文字使用。

以下為舊版文件與既有入口留存；不代表V3.3.3的有效整合來源。請優先使用上方維護入口。

---

# ScreenOCRTranslator<br>
[![ScreenTranslator使用教學](https://img.youtube.com/vi/OUdjk_U1lEE/0.jpg)](https://www.youtube.com/watch?v=OUdjk_U1lEE)<br>

![畫面預覽](images/main.jpg)<br>
![Tokens用量](images/Tokens.jpg)<br>
這款工具可以用來翻譯遊戲畫面或其他應用程式中的文字，非常方便。<br>

使用說明<br>

取得 API Key：可依你要用的引擎分別申請（Gemini / Mistral / Groq）。<br>
設定軟體：將對應 API Key 貼入各自欄位，並選擇模型；Gemini 預設為 gemini-3.1-flash-lite，Mistral Vision 預設為 mistral-large-2512。<br>
API Key 申請教學：請看 [API_KEY_GUIDE.md](API_KEY_GUIDE.md)，內含 Gemini、Mistral Vision、Groq Llama4 的登入頁說明與登入後 API Keys 頁面截圖。<br>
進行翻譯：可在主畫面設定啟動鍵盤鍵與滑鼠鍵，預設為 q 鍵 + 滑鼠左鍵，按住兩鍵後框選畫面中想要翻譯的區域。<br>
完成翻譯：系統會自動辨識並翻譯為繁體中文，並將翻譯後文字覆蓋在原始位置上。<br>
配額與用量：可點「今日引擎使用量」查看當日各模型的成功次數、失敗次數、消耗 Tokens、上限與 RPM。<br>
發佈版本：目前改為 .NET 10 Windows Forms，可用 `dotnet publish` 產出 win-x64 self-contained 單一執行檔。<br>
單檔輸出：`publish\win-x64\ScreenOCRTranslator.exe` 可直接攜帶使用；OCR 語言資料會在第一次啟動時自動解壓到使用者 AppData。<br>
建置指令：`dotnet restore`、`dotnet build -c Release`、`dotnet publish ScreenOCRTranslator.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=false -p:PublishReadyToRun=false -p:DebugType=None -p:DebugSymbols=false -o publish\win-x64`。<br>
Visual Studio 發布請使用 `FolderProfile`，不要勾選「修剪未使用的程式碼」；Windows Forms 不支援 trimming。<br>
版本說明<br>
V01.001<br>

修正 Windows「縮放與配置」設定為 125% 等非 100% 比例時，框選翻譯 overlay 會被系統放大導致整個畫面看起來放大的問題。<br>
將 WinForms 高 DPI 模式設定為 PerMonitorV2，讓框選截圖座標與 overlay 顯示維持螢幕像素一致。<br>
重新發佈 win-x64 self-contained single-file `ScreenOCRTranslator.exe`。<br>

V01.000<br>

專案架構升級為 .NET 10 SDK-style Windows Forms，支援 win-x64 self-contained single-file 發佈。<br>
OCR 語言資料改為內嵌資源，單檔執行時會自動解壓到 `%LOCALAPPDATA%\ScreenOCRTranslator\tessdata`。<br>
新增可儲存的啟動鍵設定，可分別選擇鍵盤鍵與滑鼠鍵，鍵盤部分以小寫顯示，預設為 q + 滑鼠左鍵。<br>
更新 Gemini 模型名稱為 gemini-3.1-flash-lite，舊的 gemini-3.1-flash-lite-preview 會自動改用新名稱。<br>
更新 Mistral Vision 模型為 mistral-large-2512，取代已淘汰的 Pixtral Large 雲端模型。<br>
新增多引擎自動切換機制：Gemini → Mistral Vision → Groq Llama4。<br>
當遇到配額、速率限制、模型不支援、認證失敗、網路錯誤或伺服器錯誤時，會自動切換到下一個已設定模型。<br>
全部已設定引擎都無法使用時，會顯示「所有已設定模型/API KEY皆無法使用」。<br>
新增 Mistral Vision / Llama4 的 API Key 與模型欄位，並可分別儲存。<br>
新增各 API key 申請連結（Gemini、Mistral、Groq）。<br>
新增關閉視窗提示：可選擇「關閉程式」、「縮小到右下角常駐」或「取消」。<br>
新增「今日引擎使用量」面板：顯示每個引擎/模型的成功請求、失敗計數、Tokens 用量、上限與 RPM，並每日自動更新。<br>
配額統計改為「成功請求為主、失敗另列計數」，便於判讀實際消耗。<br>
更新新版主畫面與 Tokens 用量截圖，並移除 Tokens 面板中的舊 Pixtral 佔位列。<br>
新增 `API_KEY_GUIDE.md`，提供 Gemini、Mistral Vision、Groq Llama4 的登入頁面文字說明與登入後 API Keys 頁面截圖教學。<br>

V0.94b<br>
1.送出 AI 翻譯請求時，會在滑鼠游標旁顯示「翻譯中...」。<br>
2.翻譯失敗時，會在滑鼠游標旁顯示「翻譯失敗」，2 秒後自動恢復。<br>
3.框選視窗維持灰色半透明遮罩，並讓框選邊框（淺藍外框＋紅色內框）以實色清楚顯示。<br>
4.支援縮小到右下角系統匣常駐，可從系統匣快速還原或結束程式。<br>

V0.93b<br>
1.降低圖片大小以降低Token使用量。<br>
2.提高OCR辨識率。<br>
3.顯示翻譯時間可設定，在顯示區域按滑鼠右鍵可立即取消顯示。<br>
4.增加Gemini API key申請連結。<br>
5.增加使用說明，Tokens消耗量，錯誤說明。<br>

V0.92b<br>
1.新增字型大小可隨著擷取框大小自動變化。<br>
2.拿掉Gemini 2.0系列模型，保留2.5與3.0，無法使用所以移除。<br>

V0.91b<br>
1.移除程式開啟時焦點停留在API key處，避免誤觸清空API key。<br>
2.新增雙螢幕擷取功能。<br>

V0.9b<br>
1.第一版測試版。<br>

# ScreenOCRTranslator V3.3.4

Windows 畫面翻譯工具。一般手動框選保留原位翻譯；遊戲記憶區域、自動對話、有限戰鬥及控制器操作使用外部 Reader。

V3.3.4 修正正式下載版仍顯示測試標題及程式自訂每日次數上限的問題。所有啟動方式都只記錄 HTTP 用量，不設定每日次數上限。設定頁不再列出日期與次數；請從「模型／Token用量」查看。API 供應商的費用、額度與限流仍由各供應商決定。

## 建置

需要 .NET SDK 10.0.401、Windows x64 與可還原相依套件的環境。

```powershell
pwsh -File tools/rebuild.ps1 -Output bin/rebuild
```

`src` 為 89 份產品來源，另有 SDK 產生的組件來源。專案不依賴舊版 overlay。`resources` 包含建置需要的模型、原生函式庫及授權文件。`evidence/corecompile-current.txt` 由建置時產生，列出本次實際編譯來源。

## 金鑰與資料

發行檔不包含 API Key、個人設定、翻譯歷史、遊戲檔案或存檔。首次使用須自行設定服務。既有使用者可沿用本機設定；看到已填入的金鑰，是從本機 Windows 使用者的 DPAPI 加密檔載入。

相容舊版的本機資料目錄保留 `Stage2-Test`、`Test-Shared` 名稱，避免換版後遺失既有設定。名稱不代表程式處於測試模式。不要把其中的設定、加密金鑰、歷史或 Log 加入公開壓縮包。

`SCREENOCR_DAILY_LEDGER` 可指定共用用量帳本，不再啟用每日次數限制。測試執行者仍須遵守當輪授權及預算。帳本格式錯誤時會停止請求並保留原檔，避免把損壞資料當成零用量。

## 驗證

`tests/ReleasePolicyChecks.csproj` 使用本機受控 HTTP，檢查超過 300 次仍可使用、用量紀錄、空白金鑰、DPAPI 保存、Log 遮蔽及標題。其他測試保留 V3.3.3 的快取、工作佇列、呈現與灰階送圖檢查。部分整合測試需要另外保存的私人遊戲影格；未隨來源包散布，不應把缺少資料的測試寫成 PASS。

```powershell
dotnet run --project tests/ReleasePolicyChecks.csproj -p:ProductBin="$PWD/bin/Release/net10.0-windows7.0/win-x64" -p:BaseIntermediateOutputPath="$PWD/tests/obj/ReleasePolicyChecks/" -p:OutputPath="$PWD/tests/bin/ReleasePolicyChecks/" -- evidence/release-policy
```

各測試專案共用朋友組件名稱，請為每一個測試指定不同的中間產物及輸出目錄，避免執行到上一個專案的輸出。

正式教學：https://tools-creative-workshop.lzxpan.chatgpt.site/screenocrtranslator/

V3.3.3 原始交付檔保留。V3.3.4 未變更 OCR、影像判斷、翻譯模型、快捷鍵、工作佇列或 Reader 顯示流程。

GitHub 的維護目錄未重複存放模型與原生二進位。完整建置請下載 README 首頁的完整來源 ZIP；不要使用 GitHub 自動產生的 Source code 壓縮檔代替。

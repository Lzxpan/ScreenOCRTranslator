# V3.3.3維護來源

89份實際參與編譯的手寫來源、專案、6組測試來源、設定範本及授權紀錄。對應使用者已驗收的原EXE，版本3.3.3.0，SHA-256 `83B5EAE70646589F3C7A17DF5ADD99903D8B1558327380B204897A7833B46A10`，MVID `b56bfa83-d094-45ec-a0d6-f35f16ec2932`。

專案直接編譯src/*.cs，SDK另產生1份AssemblyAttributes，共90份。沒有Convergence.targets外部來源覆寫。source-manifest.json記錄原實際編譯來源checksum；原始位元組以.gitattributes保留。

## 完整建置需要本機資源包

本次公開更新不包含模型、Tesseract及native runtime二進位、ROM、存檔、私人圖片／Log／歷史／憑證或EXE。resource-requirements.json列出另行提供的資源及SHA-256。PPOCR handoff、B8衍生模型的公開散布授權仍待確認，不能從來源可讀就推論所有模型可公開。

使用者的完整本機維護來源ZIP含必要保留資源，已在獨立目錄以.NET SDK10.0.401重建，90份新PDB來源checksum相符，解包DLL與該次build DLL相同。這不代表缺資源的公開checkout能獨立完整建置。

取得可用且有授權的相符資源後，放回resources原相對路徑，執行`powershell -NoProfile -File tools/rebuild.ps1 -Output C:\ScreenOCR-Rebuild`。不要覆蓋已驗收EXE。套件與runtime版本、SDK及建置路徑會影響MVID與輸出位元組，需核對同批PDB、來源與解包DLL。

tests的部分案例需要未公開的遊戲fixture；未附素材不列為PASS。現役對話、有限戰鬥、人工切區與排隊、Reader、中文替換、全手動原位及L1/L2/L3均保留。全面全自動與大量訓練暫停。歷史165 PASS／11 FAIL與F29不利結果不改；本輪2個cache小樣本P95約+6ms及完整Observe效能未新驗仍揭露，不宣告全部工程守門通過。

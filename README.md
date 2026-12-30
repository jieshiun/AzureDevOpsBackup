# AzureDevOpsBackup

以 .NET 10 ASP.NET Core MVC 建立的 Azure DevOps Git 儲存庫備份管理系統。繁體中文介面支援來源同步、每日任務、手動備份、工作進度、歷程與 CSV、備份下載、通知及系統健康查詢。

## 系統儀表板

![Azure DevOps 備份管理儀表板（模擬資料）](docs/images/dashboard-demo.jpg)

以上使用虛構資料呈現目前介面，包含備份概況、近七天狀態與新增容量、容量排行、失敗及逾期清單。

## 架構與備份內容

```mermaid
flowchart TB
    Web("MVC 管理介面")
    Sync("同步與排程服務")
    Tables("Table 設定與工作")
    Admin("管理員")
    Dispatch("待派送工作掃描")
    Notify("通知與摘要服務")
    Queue("Queue")
    SendGrid("SendGrid")
    Worker("備份 Worker")
    Blob("Blob 備份（Bundle／選用 ZIP）")
    Files("Azure Files 工作目錄")
    DevOps("Azure DevOps")

    Admin --> Web
    Web -->|簽發 SAS| Admin
    Admin -->|唯讀下載| Blob
    Web --> Tables
    Sync --> Tables
    Sync --> DevOps
    Tables --> Dispatch
    Tables --> Notify
    Dispatch --> Queue
    Queue --> Worker
    Worker -->|更新狀態| Tables
    Worker --> Blob
    Worker --> Files
    Worker --> DevOps
    Notify --> SendGrid

    classDef default fill:#e5f3ff,stroke:#d3dce3,stroke-width:1.5px,color:#005ba8,rx:22,ry:22;
    linkStyle default stroke:#999,stroke-width:1.5px;
```

管理介面與背景服務部署於同一個 Windows App Service 應用程式。備份工作經 Queue 交由 Worker 執行，使用 Azure Files 作為暫存工作目錄，將 Bundle 與依設定產生的 ZIP 儲存至 Blob，並更新 Table 中的工作狀態。圖中僅呈現主要資料流；租約、共用金鑰環、完成事件投影與清理機制省略。

- 部署於 Windows Code App Service；背景派送、備份、排程、維護與郵件均在同一應用程式執行。
- 以系統指派 Managed Identity 存取 Azure DevOps；Git 使用 Portable Git for Windows。
- 同一 Azure Storage Account 提供九張 Table、`backup-jobs` Queue、`backups`／`control` Blob 容器及 Azure Files `workspace`。
- 每次以 mirror 取得來源，產製可獨立復原的 Bundle；可選擇是否另外產生各分支檔案快照 ZIP，ZIP 附 `_manifest.json`。
- Blob 租約管理跨執行個體互斥及全站併發；完成事件投影後建立下載索引。SendGrid 提供失敗通知、同類失敗彙整與每日摘要。

在「系統設定 → 修改一般設定」可開關「備份 ZIP」，預設開啟。關閉後，新開始的工作只產生與上傳 Bundle，節省 ZIP 的處理時間及儲存空間；既有備份不受影響。操作與生效範圍見 [部署與操作](docs/部署與操作.md#zip-備份開關)。Bundle 保存 Git 可達物件與 refs；ZIP 保存分支快照。LFS 實體物件、子模組內部資料、工作項目、權限與平台設定不在備份範圍內。

## 開始使用

1. 準備 Windows x64、可建置 `net10.0` 的 SDK，以及支援 reftable 的 Git。
2. 依 [部署與操作](docs/部署與操作.md) 建立 Azure 資源與設定。
3. 參照 [設定範本](docs/appsettings.example.json)，透過環境變數提供實際值；儲存庫內的 appsettings 僅提供一般記錄設定。
4. 依 [本機測試](docs/本機測試.md) 還原、建置及測試。

新同步專案預設啟用且採 `All`，作用中的來源可立即符合備份資格，沒有人工核准步驟。請在建立每日任務前核對來源範圍。目前介面可設定任務範圍，沒有修改專案選取政策的入口。

「任務 → 備份任務」清單提供可排序的「上次執行耗時」，以時、分、秒顯示最近一批已結束工作的整體等待時間（含排隊），供執行前參考。舊紀錄未記錄任務 ID，更新後須執行一次並等該批工作全部結束才會顯示；詳見 [耗時欄位說明](docs/部署與操作.md#上次執行耗時)。

## 專案結構

| 路徑 | 內容 |
|---|---|
| `src/AzureDevOpsBackup` | MVC、API、服務、背景工作及靜態介面 |
| `tests/AzureDevOpsBackup.Tests` | 規則、Git、HTTP、工作區及 Azurite 整合測試 |
| `docs` | 部署、測試、實作狀態、復原與第三方授權 |

## 文件

- [實作狀態與待辦](docs/開發計畫.md)
- [驗證狀態](docs/驗收紀錄.md)
- [災難復原](docs/災難復原.md)
- [第三方授權](docs/第三方授權.md)

## 提交至 GitHub

提交原始碼、文件與兩個 `packages.lock.json`。`publish`、`bin`、`obj`、Portable Git 解壓目錄、測試輸出及個人發佈設定由 `.gitignore` 排除。實際帳密、Storage Key、SendGrid Key、SAS 與發佈認證應保存在部署環境，不能放入提交內容。

若工作目錄尚未初始化 Git，先建立儲存庫。提交前用 `git status --short` 與 `git diff --cached` 核對內容，再推送。


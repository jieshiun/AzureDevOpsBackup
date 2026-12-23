# AzureDevOpsBackup

以 .NET 10 ASP.NET Core MVC 建立的 Azure DevOps Git 儲存庫備份管理系統。繁體中文介面支援來源同步、每日任務、手動備份、工作進度、歷程與 CSV、備份下載、通知及系統健康查詢。

## 系統儀表板

![Azure DevOps 備份管理儀表板（模擬資料）](docs/images/dashboard-demo.jpg)

以上使用虛構資料呈現目前介面，包含備份概況、近七天狀態與新增容量、容量排行、失敗及逾期清單。

## 架構與備份內容

```mermaid
flowchart TB
    Admin["管理員瀏覽器"]
    DevOps["Azure DevOps Organizations<br/>專案、儲存庫與 Git refs"]
    SendGrid["SendGrid"]
    Mailbox["通知收件人"]

    subgraph AppService["Windows Code App Service · 同一個 .NET 10 MVC 應用程式"]
        Web["Razor 管理介面與 JSON API<br/>Cookie 登入、CSRF、操作稽核"]
        Schedule["排程與來源同步<br/>ScheduleLoop"]
        Dispatch["工作派送<br/>DispatchLoop"]
        Worker["備份執行<br/>WorkerLoop / BackupWorker"]
        Git["Portable Git<br/>mirror → Bundle 與分支 ZIP"]
        Maintenance["維護與完成事件投影<br/>MaintenanceLoop"]
        Notifications["即時通知、失敗彙整與每日摘要<br/>MailLoop"]
        Identity["系統指派 Managed Identity<br/>取得 Azure DevOps 存取權杖"]
    end

    subgraph Storage["單一 Azure Storage Account"]
        Tables["Azure Table · 九張資料表<br/>來源、任務、工作、歷程、設定與稽核"]
        Queue["Azure Queue<br/>backup-jobs"]
        Files["Azure Files · workspace<br/>掛載工作區與暫存產物"]
        Backups["Blob · backups<br/>Bundle、ZIP 與保留標記"]
        Control["Blob · control<br/>分散式租約、併發名額、共用金鑰環"]
    end

    Admin <-->|"HTTPS"| Web
    Web <-->|"來源、任務、工作與查詢"| Tables
    Web -->|"簽發單檔唯讀 SAS"| Backups
    Admin -->|"透過短效 SAS 直接下載"| Backups
    Web -->|"Cookie 金鑰環"| Control
    Schedule <-->|"同步結果與排程工作"| Tables
    Schedule -->|"REST 來源探索"| DevOps
    Identity -.->|"身分驗證"| Schedule
    Identity -.->|"身分驗證"| Git
    Dispatch -->|"讀取 Pending 工作"| Tables
    Dispatch -->|"派送"| Queue
    Queue -->|"消費訊息"| Worker
    Worker <-->|"狀態、心跳與完成事件"| Tables
    Worker --> Git
    Git -->|"HTTPS mirror clone"| DevOps
    Git <-->|"讀寫暫存檔"| Files
    Worker -->|"上傳與發布雙檔"| Backups
    Worker -->|"同庫互斥與全站併發"| Control
    Maintenance <-->|"歷程與下載索引投影、紀錄清理"| Tables
    Maintenance -->|"檔案存在對帳"| Backups
    Maintenance -->|"終態暫存清理"| Files
    Notifications <-->|"通知事件與寄送結果"| Tables
    Notifications -->|"Mail Send API"| SendGrid
    SendGrid --> Mailbox
```

背景迴圈與 Web 共用應用程式及儲存資源；可有多個 App Service 執行個體，透過 `control` 的 Blob 租約協調排程、派送、維護、通知及備份併發。完成事件投影至歷程與檔案索引後，管理員才可透過介面取得下載連結。

- 部署於 Windows Code App Service；背景派送、備份、排程、維護與郵件均在同一應用程式執行。
- 以系統指派 Managed Identity 存取 Azure DevOps；Git 使用 Portable Git for Windows。
- 同一 Azure Storage Account 提供九張 Table、`backup-jobs` Queue、`backups`／`control` Blob 容器及 Azure Files `workspace`。
- 每次以 mirror 取得來源，產製可獨立復原的 Bundle 及各分支檔案快照 ZIP；ZIP 附 `_manifest.json`。
- Blob 租約管理跨執行個體互斥及全站併發；完成事件投影後建立下載索引。SendGrid 提供失敗通知、同類失敗彙整與每日摘要。

Bundle 保存 Git 可達物件與 refs；ZIP 保存分支快照。LFS 實體物件、子模組內部資料、工作項目、權限與平台設定不在備份範圍內。

## 開始使用

1. 準備 Windows x64、可建置 `net10.0` 的 SDK，以及支援 reftable 的 Git。
2. 依 [部署與操作](docs/部署與操作.md) 建立 Azure 資源與設定。
3. 參照 [設定範本](docs/appsettings.example.json)，透過環境變數提供實際值；儲存庫內的 appsettings 僅提供一般記錄設定。
4. 依 [本機測試](docs/本機測試.md) 還原、建置及測試。

新同步專案預設啟用且採 `All`，作用中的來源可立即符合備份資格，沒有人工核准步驟。請在建立每日任務前核對來源範圍。目前介面可設定任務範圍，沒有修改專案選取政策的入口。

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


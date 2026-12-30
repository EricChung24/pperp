# PPERP：收貨、檢驗、預留、出貨、退貨、報廢、登入，加上手機畫面

PPERP 第一版的核心 API，用 **ASP.NET Core 10（C#）** 加 **PostgreSQL** 寫成；手機畫面（登入、待檢清單、檢驗判定）用 **React + TypeScript**，打包後由 API 一起提供。
每支 API 都在一筆交易裡照正確順序寫庫存異動、預留和單據狀態；任何一步出錯，整筆撤銷。


PPERP 是一套給「網路賣電子零件」這類公司用的進銷存系統，第一版先做倉庫最常碰到的事：收貨、品檢、隔離與放行、預留、出貨、退貨、報廢。

**快速開始**（細節看下面「在 Windows 上跑起來」）

1. 裝好 .NET 10 SDK 和 PostgreSQL。
2. 建資料庫並放範例資料：`psql -U postgres -c "CREATE DATABASE pperp"`，再跑 `database/schema.sql`、`database/seed.sql`。
3. 改 `src/Pperp.Api/appsettings.Development.json` 裡的資料庫密碼，然後 `dotnet run --project src/Pperp.Api`。
4. 打開 http://localhost:5080 ，用 `qc@example.com`／`demo1234` 登入。

> 範例帳號、密碼和 `DEV-ONLY` 開頭的登入金鑰都是示範用的假資料。正式環境請用環境變數 `Jwt__Key` 設一組自己的隨機金鑰，並換掉資料庫密碼；程式在正式環境看到示範金鑰會拒絕啟動。

## 先用一個比喻看懂結構

把整個系統想成一間餐廳：

| 餐廳 | 這個專案 | 檔案 |
| --- | --- | --- |
| 櫃台：接單、出餐 | Endpoints：接 HTTP 請求、回傳結果 | `Features/*/*Endpoints.cs` |
| 點菜單 | Models：請求與回應的格式 | `Features/*/*Models.cs` |
| 廚房：照步驟做菜 | Service：業務邏輯，一步一步寫資料庫 | `Features/*/*Service.cs` |
| 食安檢查：做錯了直接擋下 | 資料庫的規則與觸發器 | `database/schema.sql` |
| 客訴窗口：用客人聽得懂的話說明 | 統一錯誤處理 | `Errors/ErrorHandlingMiddleware.cs` |

就算 Service 有地方寫漏，資料庫的規則還是會擋下（例如庫存不能變負數），這是兩道防線。

```
pperp/
├─ docs/ui-style.md             畫面樣式規則（字級、顏色、間距）
├─ database/                    schema.sql（建表）、seed.sql（範例資料）、checks.sql（檢查）
├─ src/Pperp.Api/
│  ├─ Program.cs                入口：設定資料庫連線、註冊各組 API
│  ├─ appsettings*.json         設定；開發用的連線字串和示範金鑰在 Development 檔
│  ├─ wwwroot/                  打包好的手機畫面（由 web/ 產生）
│  ├─ api.http                  範例請求，點一下就能送
│  ├─ Errors/                   錯誤格式與統一處理
│  ├─ Shared/                   日期換算、中文名稱、批的共用操作（改狀態、寫流水、扣隔離區）
│  └─ Features/
│     ├─ Receiving/             收貨、上架
│     ├─ Inspections/           檢驗判定（合格、隔離、拆批、退供應商草稿）
│     ├─ Login/                 登入、我是誰
│     ├─ Lots/                  烘烤完成、報廢、放行
│     ├─ Returns/               退貨給供應商、客戶退貨
│     ├─ Reservations/          預留、放掉預留
│     └─ Shipping/              出貨（含拆零、包裝檢查）
├─ tests/Pperp.Api.Tests/       整合測試，用範例資料跑
└─ web/                         手機畫面的原始碼（React + TypeScript）
```

## API 一覽

| 方法 | 網址 | 做什麼 |
| --- | --- | --- |
| POST | `/api/auth/login` | 登入：用 email 和密碼換 token（門禁卡） |
| GET | `/api/auth/me` | 我是誰、有哪些角色 |
| POST | `/api/receipts` | 照採購單收貨：建批、寫 receive 流水、更新採購單、產生應付 |
| POST | `/api/receipts/{id}/putaway` | 上架：從收貨區搬到儲位，全部上架完收貨單才完成 |
| GET | `/api/inspections/pending` | 待檢清單：還沒判定的貨 |
| GET | `/api/inspections/{id}` | 一筆檢驗的明細和這次要檢查的項目（判定畫面用） |
| GET | `/api/users/approvers` | 可以簽核的主管，不含自己（判定畫面選簽核人用） |
| POST | `/api/inspections/{id}/judge` | 檢驗判定：合格、不合格（隔離／退供應商）、部分合格（拆批）、要先烘烤 |
| POST | `/api/lots/{id}/bake` | 烘烤完成：批回到待檢，開一筆新的檢驗等人重驗 |
| POST | `/api/lots/{id}/scrap` | 報廢隔離中的貨：主管簽核、開報廢單、扣庫存 |
| POST | `/api/lots/{id}/release` | 放行隔離中的貨：主管簽核，放回儲位、恢復可用；可以只放一部分（拆子批） |
| POST | `/api/returns/{id}/ship` | 退貨給供應商：從隔離區出貨，可以分幾次退，應付帳款扣回 |
| POST | `/api/reservations` | 預留：自動挑最舊、符合客戶要求的批，或指定批 |
| POST | `/api/reservations/{id}/release` | 放掉預留 |
| POST | `/api/shipments` | 出貨：照預留揀貨、拆零、包裝檢查、扣庫存、產生應收 |
| POST | `/api/customer-returns` | 開客戶退貨單：對到原本的出貨，不能退超過出貨量 |
| POST | `/api/customer-returns/{id}/receive` | 收回客戶退回的貨，先放收貨區 |
| POST | `/api/customer-returns/{id}/judge` | 判定每一行：可再賣、要烘烤、報廢；完成後扣回應收、結案 |

### 錯誤回應

所有錯誤都長這樣，`message` 是可以直接給現場看的中文：

```json
{
  "code": "INSUFFICIENT_STOCK",
  "message": "可賣量不足：STM32F103C8T6 這一行還要 5000，符合條件的可賣量只有 1700",
  "details": { "needed": 5000, "available": 1700, "requirement": "日期在 24 個月內" }
}
```

| 代碼 | HTTP | 什麼時候會出現 |
| --- | --- | --- |
| `OVER_RECEIVE` | 409 | 收貨數量超過採購單 |
| `LOT_NO_REQUIRED` | 400 | 要掃原廠標籤的品項沒帶批號 |
| `TRACK_DATE_REQUIRED` | 400 | 要掃原廠標籤的品項沒帶 Date Code 或效期 |
| `STORAGE_MISMATCH` | 409 | 濕敏件放到沒有防潮條件的儲位 |
| `LOT_NOT_AVAILABLE` | 409 | 這一批在隔離、待檢、凍結中，不能上架或預留 |
| `DATE_REQUIREMENT_NOT_MET` | 409 | 指定的批不符合客戶的日期要求 |
| `INSUFFICIENT_STOCK` | 409 | 可賣量不夠 |
| `WRONG_LOT` | 409 | 出貨時掃到的不是預留的那一捲 |
| `PACK_CHECK_MISSING` | 422 | 濕敏件的乾燥包、濕度卡、真空封口沒打勾 |
| `SAME_PERSON` | 409 | 收這批貨的人想自己驗 |
| `NOT_INSPECTOR` | 403 | 判定的人沒有品檢或主管角色 |
| `REASON_REQUIRED` | 400 | 判不合格、部分合格、要烘烤，卻沒寫原因 |
| `CHECKLIST_INCOMPLETE` | 422 | 檢查表有項目沒填 |
| `CHECKLIST_FAILED` | 422 | 有項目沒通過，卻想判合格 |
| `APPROVAL_REQUIRED` | 400 | 判不合格或部分合格，沒帶主管 |
| `SELF_APPROVAL` | 409 | 判定的人自己簽自己的判定 |
| `NOT_APPROVER` | 403 | 簽核的人不是主管 |
| `BAD_PASS_QTY` | 400 | 部分合格的合格數量不在 0 到整批之間 |
| `ALREADY_JUDGED` | 409 | 同一筆檢驗判第二次 |
| `LOT_NOT_NEEDS_BAKE` | 409 | 登記烘烤，但這批不是「需烘烤」 |
| `BAD_BAKE` | 400 | 烘烤時數或溫度不是正數 |
| `LOT_NOT_QUARANTINED` | 409 | 想報廢不在隔離中的批 |
| `NOTHING_TO_SCRAP` | 409 | 隔離區沒貨，或隔離中的貨全部排在退貨單上 |
| `OVER_SCRAP` | 409 | 報廢數量超過「隔離區 − 等著退回供應商的量」 |
| `NOT_SUPPLIER_RETURN` | 409 | 拿客戶退回的單去做退給供應商的出貨 |
| `RETURN_CLOSED` | 409 | 退貨單已經全部退出或結案 |
| `OVER_RETURN` | 409 | 這次退的量超過這一行還沒退的量 |
| `NOT_IN_QUARANTINE` | 409 | 隔離區的量不夠退（合格的貨不能拿去退） |
| `NOT_ALLOWED` | 403 | 角色不對，例如客服想出貨退回供應商 |
| `UNAUTHORIZED` | 401 | 沒帶 token，或 token 過期、被改過 |
| `LOGIN_FAILED` | 401 | 帳號或密碼錯誤，或帳號已停用 |
| `FORBIDDEN` | 403 | 登入的人角色不對，這個按鈕按不下去 |
| `NOTHING_TO_RELEASE` | 409 | 隔離區沒貨，或隔離中的貨全部排在退貨單上 |
| `OVER_RELEASE` | 409 | 放行數量超過「隔離區 − 等著退回供應商的量」 |
| `SPLIT_ACROSS_LOCATIONS` | 409 | 部分放行，但這批分散在好幾個隔離儲位 |
| `BAD_LOCATION` | 409 | 放回的不是這個倉庫可以放貨的一般儲位 |
| `SHIPMENT_NOT_SHIPPED` | 409 | 對到的出貨單還沒出貨 |
| `NOT_CUSTOMER_RETURN` | 409 | 拿退給供應商的單去做客戶退貨的收回或判定 |
| `BAD_STATUS` | 409 | 客戶退貨單的步驟順序不對，例如還沒收回就判定 |
| `JUDGE_INCOMPLETE` | 400 | 客戶退貨還有收到的行沒判定 |
| `OPENED_SPLIT` | 409 | 已拆封的拆零小包判「可再賣」 |
| `LOT_NOT_RESTOCKABLE` | 409 | 退回的批目前隔離中、凍結等，不能直接上架 |
| `LOCATION_REQUIRED` | 400 | 判「可再賣」卻沒指定放回哪個儲位 |
| `DB_RULE` | 409 | 程式沒先檢查到，但被資料庫規則擋下 |

## 檢驗判定怎麼運作

向現貨商買的貨，收進來不會直接能賣，而是放在**待檢區**、狀態是「待檢」。品檢驗完呼叫判定 API，系統在同一筆交易裡做完下面的事。

用機場安檢來想：行李（貨）先放在檢查台（待檢區），安檢員（品檢）看完，沒問題就放行（可上架），有問題就整件扣下（隔離），或是把有問題的那一包拿出來、其他放行（部分合格拆批）。

| 判定 | 批的狀態 | 庫存怎麼動 | 要主管簽核 |
| --- | --- | --- | --- |
| `pass` 合格 | 待檢 → 可用 | 不動，留在待檢區等上架 | 不用 |
| `fail` 不合格 | 待檢 → 隔離 | 整批從待檢區搬到隔離區（`quarantine` 流水） | 要 |
| `partial` 部分合格 | 母批：待檢 → 可用；子批：隔離 | 不合格的數量拆成子批（`split_out` + `split_in`），子批搬到隔離區（`quarantine`） | 要 |
| `bake` 要先烘烤 | 待檢 → 需烘烤 | 不動 | 不用 |

三條人的規則：

1. **收貨的人不能驗自己收的貨**（API 先擋，資料庫的 CHECK 再擋一次）。
2. **判定要有品檢或主管角色**。
3. **不合格、部分合格要主管簽核，而且簽的人不能是判定的人**。簽核會寫進 `approvals`，誰提出、誰簽、什麼時候簽都查得到。

兩種紀錄分開放：

- **狀態變化**（待檢 → 可用、待檢 → 隔離）寫進 `lot_events`：誰改的、從什麼改成什麼、為什麼。
- **數量和位置變化**（拆批、搬到隔離區）寫進 `stock_moves`，每一筆都標 `doc_type = 'inspection'`，查得到是哪一次檢驗造成的。

`rejectAction` 選 `return_to_supplier` 的話，會順便開一張**退貨單草稿**（退給供應商、原因是品質），等倉管真的出貨退回。只選 `quarantine` 的話就先隔離，之後再決定退回或報廢。

檢查表的項目跟著產業模板走：半導體模板要檢查標籤、外觀、真空包裝、濕度卡。每一項都要填；判合格的話每一項都要打勾。

部分合格之後上架，只會搬**留在待檢區的量**（例如 2,500 顆裡合格的 2,000 顆），拆走的 500 顆不會被一起搬上架。

## 檢驗之後：烘烤、報廢、退貨

判定完不是結束。被判「要先烘烤」或「隔離」的貨，接下來走這三條路：

```
待檢 ──判要烘烤──▶ 需烘烤 ──烘烤完成──▶ 待檢（新的一筆檢驗）──再判一次
待檢 ──判不合格──▶ 隔離 ──┬─ 退給供應商（可以分幾次）──▶ 退光了：已用完
                          └─ 報廢（主管簽核）─────────▶ 扣光了：報廢
```

**烘烤完成**（`POST /api/lots/{id}/bake`）

- 只有「需烘烤」的批可以登記。寫一筆 `baked` 事件（幾度、幾小時），拆封時間歸零。
- 批回到「待檢」，並開一筆**新的檢驗**，舊的那筆判定紀錄留著不動。
- 登記烘烤的人不能自己重驗，跟「收貨的人不能自己驗」是同一條規則。

**報廢**（`POST /api/lots/{id}/scrap`）

- 只有隔離中的貨可以報廢；可用的貨要先判不合格，不能直接丟。
- 一定要寫原因，要主管簽核，不能自己簽自己。
- 會開一張報廢單（`scraps` 表，單號 SC-），從隔離區寫 `scrap` 流水扣庫存。
- **排在退貨單上等著退回供應商的量不能報廢**。例如隔離區 2,500、退貨單還要退 1,000，最多只能報廢 1,500。
- 一批扣光了，狀態改成「報廢」；只報廢一部分，剩下的繼續隔離。

**退貨給供應商**（`POST /api/returns/{id}/ship`）

- 只能用「退給供應商」的退貨單，而且貨一定從隔離區出，合格的貨不能拿去退。
- 可以分幾次退：帶 `lines` 指定這次每一行退多少；不帶就是剩下的全部。
- 每一行記著已退多少（`qty_done_base`），不能退超過。
- 退貨單狀態：退了一部分 → `partially_shipped`，全部退完 → `shipped`。
- 退掉的貨不用付錢：每退一次就寫一筆**負的應付帳款**，金額用採購單價換算。
- 一批退光了，狀態改成「已用完」。

## 登入與權限

用門禁卡來想：

- **登入**：到櫃台用 email 和密碼換一張門禁卡（token）。卡上寫著你是誰、有哪些角色，8 小時內有效。
- **打 API**：每次都要刷卡，也就是在請求標頭帶 `Authorization: Bearer <token>`。沒帶卡回 401，卡上的角色不對回 403。
- **操作人**：一律以卡上的人為準。請求內容裡寫別人的 `userId` 或 `inspectorId` 都會被忽略，所以收貨單、判定、簽核紀錄上的人一定是真正登入的那個人。

誰可以按哪些按鈕（主管每一組都可以）：

| 按鈕 | 倉管 | 品檢 | 客服 | 主管 |
| --- | --- | --- | --- | --- |
| 收貨、上架、出貨、退貨給供應商、收回客戶退貨 | ✓ | | | ✓ |
| 檢驗判定、放行、判定客戶退貨 | | ✓ | | ✓ |
| 待檢清單、登記烘烤、提出報廢 | ✓ | ✓ | | ✓ |
| 預留、放掉預留、開客戶退貨單 | | | ✓ | ✓ |

這張表寫在 `Shared/Auth.cs` 的 `PolicyRoles`，要調整誰能按什麼，改那裡就好。業務規則還是照舊在 Service 裡檢查：例如簽核的人要是主管、收貨的人不能驗自己收的貨，這是第二道防線。

範例帳號的密碼都是 `demo1234`：

| 帳號 | 角色 |
| --- | --- |
| warehouse@example.com | 倉管（陳倉管） |
| qc@example.com | 品檢（黃品檢） |
| sales@example.com | 客服（張客服） |
| manager@example.com | 主管（李主管） |

資料庫只存密碼「加鹽、算十萬次」之後的結果（PBKDF2-SHA256），不存原文。

**上線前一定要換掉簽 token 的金鑰。** `appsettings.json` 裡的 `Jwt:Key` 是開發用的（開頭是 `DEV-ONLY`），誰拿到它就能自己做門禁卡。現在程式會自己擋：不是開發環境又還在用示範金鑰，或金鑰不到 32 個字元，API 根本不會啟動。正式環境用環境變數蓋過去：

```powershell
$env:Jwt__Key = "換成一串 32 個字元以上的亂碼"
```

其他防護：

| 項目 | 怎麼做 |
| --- | --- |
| 猜密碼 | 同一個來源一分鐘最多登入 10 次，超過回 429「一分鐘內登入太多次」。次數在設定 `Login:MaxAttemptsPerMinute` 改 |
| 猜帳號 | 帳號不存在也照樣算一次密碼，回應時間跟密碼錯一樣，量時間也猜不出哪個帳號存在 |
| 帳號停用 | 停用後手上的 token 馬上失效（回 401 `ACCOUNT_DISABLED`），不用等 8 小時過期；畫面會說「這個帳號已停用」 |
| 信箱大小寫 | 登入不分大小寫，資料庫也不准建只差大小寫的第二個帳號 |
| 瀏覽器 | 每個回應都帶防護標頭：不准被別的網站嵌入、只載入自己網站的程式和樣式 |
| Swagger | 只在開發環境打開；正式環境要用，設定 `Swagger:Enabled = true` |

## 隔離後放行

判錯隔離的貨，用 `POST /api/lots/{id}/release` 放回來：

- 品檢或主管提出，**另一位主管簽核**，不能自己簽自己。
- 要寫原因，要指定放回哪個儲位，保管條件要對得上（濕敏件只能放防潮儲位）。
- 不填數量就放「隔離區裡沒排進退貨單的全部」，批改回「可用」。
- 只放一部分時，一批只能有一個狀態，所以**放行的量會拆成新的子批**、改成可用；母批剩下的繼續隔離。
- 排在退貨單上等著退回供應商的量不能放行，要先調整退貨單。
- 庫存流水寫 `release`，`doc_type` 是 `approval`，查得到是哪一次簽核放行的。

## 客戶退貨

客戶退貨分三步，三個人做：

1. **客服開單**（`POST /api/customer-returns`）：一定要對到原本的出貨單和出貨明細。每一行退的量不能超過「出貨量 − 已經退過的」。
2. **倉管收回**（`/receive`）：貨先放收貨區，寫 `return_in` 流水。收貨區的貨不會被預留、也不會被揀到。可以只收到一部分。
3. **品檢判定**（`/judge`）：收到的每一行都要判，一次判完：
   - `restock` 可再賣：從收貨區上架到指定儲位。**已拆封的拆零小包不能選**。
   - `bake` 要烘烤：退回的量拆成子批、狀態「需烘烤」、搬到隔離區。烘完（`/api/lots/{id}/bake`）會回到隔離，再由主管放行。
   - `scrap` 報廢：從收貨區扣掉，要主管簽核。

判完就扣回應收帳款（一筆負的應收，照訂單單價、按實際收到的量算），退貨單結案。

## 前端畫面：登入、待檢清單、檢驗判定

手機優先的三頁畫面，外觀走手機原生 App 風格：淺灰底、白色圓角分組清單，深綠只用在按鈕和選中狀態。用 **React + TypeScript** 寫，原始碼在 `web/`。

樣式的數值跟展示頁共用同一份規則（`docs/ui-style.md`），兩邊看起來是同一套產品：

| 項目 | 怎麼做 |
| --- | --- |
| 字級 | 內文 17px、次要 15px、註記 13px；頁面大標題 32px；輸入框至少 17px，iPhone 點進去不會自動放大 |
| 間距 | 頁面左右 16px（電腦 32px、最寬 720px）；區塊之間 20px；清單列上下 11px |
| 卡片 | 白底圓角 12px，標題放在卡片裡第一行 |
| 按鈕 | 主要按鈕深綠實心，一個畫面一顆；按下變淡、不能按時更淡；文字寫做完會怎樣，例如「判定為合格」 |
| 分段選擇 | 灰底，選中那段是白色滑塊加淡陰影（深色模式是深灰） |
| 載入 | 灰色骨架加流光，不用轉圈 |
| 空的時候 | 置中一個灰色圖示加一句話 |
| 讀不到時 | 左邊紅線的卡片，寫「資料不受影響」，有「重試」 |
| 確認送出 | 從下面跳出動作選單：上面寫要做什麼，下面一顆獨立的「取消」 |
| 深色模式 | 跟著手機設定自動切換；舊版 iOS（17.4 以前）也看得到正確顏色；iPhone 網址列顏色跟著換 |
| 動效 | 進下一頁從右邊推入、返回從左邊；面板由下往上；手機開了「減少動態效果」就全部關掉 |
| 數字看板 | 待檢清單上面一排數字：等你判定、等超過 4 小時（紅字）、今天收進來；點一格就只看那幾批，再點一次看全部；是 0 的收成一句話 |
| 電腦版 | 螢幕 960px 以上變寬版（最寬 1120px）：左邊清單、右邊直接判定，不用換頁；判完左邊清單自動更新 |
| 手機清單 | 每批兩行：品名和數量一行，批號、供應商、收貨時間一行 |
| 返回 | 返回鍵在左上角，寫上一頁的名字（‹ 待檢清單）；回到清單時捲回剛剛的位置，清單直接出現、不先閃一下 |
| 鍵盤 | 打字時底部的送出列先收起來，不會擋住欄位；鍵盤跳出後正在打的欄位會捲到看得到的地方 |
| 數量欄位 | 可以打全形數字或千分位逗號，例如「２,０００」也算 2000 |
| 長文字、大數字 | 很長的料號、批號會自己換行，不會撐破畫面；右邊的數量不換行，最多佔一半寬 |
| 離線 | 頁面頂端出現橘色橫條，判定按鈕不能按；已經填的內容不會不見 |
| 無障礙 | 判定結果可以用方向鍵切換；面板打開時 Tab 只在面板裡轉，關掉後焦點回到原本的按鈕；每頁有自己的分頁標題 |

| 畫面 | 網址 | 做什麼 |
| --- | --- | --- |
| 登入 | `#login` | email ＋ 密碼登入；下面有範例帳號，點一下就填好 |
| 待檢清單 | `#pending` | 列出待檢的每一批：品名、數量、批號、供應商、收貨時間 |
| 檢驗判定 | `#inspection-編號` | 看這批貨的資料 → 逐項打開檢查開關 → 選結果 → 確認送出 |

判定畫面會先在畫面上擋一次（規則跟後端一樣），按鈕下面直接寫出「還不能送出的原因」：

- 檢查項目沒全部打開，不能判合格。
- 不合格、部分合格、要烘烤一定要寫原因。
- 部分合格的合格數量要在 1 到「整批 − 1」之間。
- 不合格、部分合格要選另一位主管簽核。

送出前會從下方跳出確認選單，寫清楚這批貨、數量、原因和簽核主管；送出後告訴你這批貨現在在哪、下一步是什麼，還有一顆「判下一批」直接接著判。後端擋下的錯誤（例如「收這批貨的人不能自己驗」）會照原文顯示在畫面最上方。倉管登入只能看，畫面會說判定是品檢或主管的工作，給一顆「換個身份登入」；客服沒有檢驗畫面。

待檢清單可以下拉重新整理、用品名／批號／供應商搜尋；等超過 4 小時的那批會標「等很久了」。右上角點自己的名字可以登出。

### 只想用：不用裝 Node.js

壓縮檔裡的 `src\Pperp.Api\wwwroot` 已經放好打包過的畫面。照下面「在 Windows 上跑起來」把 API 跑起來，瀏覽器打開：

```
http://localhost:5080
```

就是登入頁。Swagger 改在 http://localhost:5080/swagger 。

**用 iPhone 看**（手機和電腦要連同一個 Wi-Fi）：

1. 啟動時讓區網連得到：`dotnet run --project src\Pperp.Api --urls http://0.0.0.0:5080`
2. Windows 跳出防火牆詢問時，勾「私人網路」允許。
3. 在 PowerShell 打 `ipconfig`，找到「IPv4 位址」，例如 `192.168.1.23`。
4. iPhone 的 Safari 打開 `http://192.168.1.23:5080`。

### 要改畫面：裝 Node.js

1. 安裝 Node.js 22 LTS（免費）：到 https://nodejs.org 下載，或在 PowerShell 打 `winget install OpenJS.NodeJS.LTS`。裝完重開 PowerShell，打 `node -v` 確認。
2. 第一次先裝套件：

```powershell
cd web
npm install
```

3. 開發模式（改了存檔，畫面馬上更新）：先在另一個 PowerShell 把 API 跑起來，再在 `web` 資料夾：

```powershell
npm run dev
```

打開 http://localhost:5173 。畫面跑在 5173，打 `/api` 的請求會自動轉給 5080 的 API。

4. 改好了要放回 API 一起提供：

```powershell
npm run build
```

會重新產生 `src\Pperp.Api\wwwroot`，之後 `dotnet run` 打開 5080 就是新的畫面。

5. 假資料預覽版（不連 API，可以直接放到網頁上給人看）：`npm run build:preview`，輸出在 `web\dist-preview`。

### 前端的測試

在 `web` 資料夾：

```powershell
npm test
```

41 個測試，用假資料 API 把整個畫面跑一遍，例如：

- `登入成功後看到待檢清單和自己的名字`
- `全部打勾才能判合格，確認後顯示結果`
- `後端擋下時把原因顯示出來：主管不能驗自己收的貨`
- `token 失效（401）會通知畫面回登入頁；登入本身失敗則不會`

### 前端怎麼讀

```
web/
├─ index.html
├─ vite.config.ts           打包設定：開發時轉 /api、正式版輸出到 wwwroot
└─ src/
   ├─ main.tsx              入口：決定連真的 API 還是假資料
   ├─ App.tsx               三頁怎麼切換（看網址的 #）、登入狀態
   ├─ session.ts            token 存在哪、誰能判定
   ├─ api/
   │  ├─ types.ts           跟後端 JSON 對應的型別、Api 介面
   │  ├─ http.ts            真的 API：fetch ＋ 帶 token ＋ 把錯誤轉成中文訊息
   │  └─ mock.ts            假資料 API：規則和錯誤訊息照後端寫
   ├─ pages/                Login、Pending、Judge 三頁
   ├─ components/ui.tsx     導覽列、分組清單、開關、分段控制、底部面板
   ├─ styles.css            顏色和字級（只用 20／16／15／13 四種）
   └─ test/                 前端測試
```

建議順序：`api/types.ts` → `api/http.ts` → `App.tsx` → `pages/Judge.tsx`。`Api` 是一個介面，真的 API 和假資料都照它做，所以畫面不用管資料從哪來。

## 在 Windows 上跑起來

### 1. 安裝 .NET 10 SDK

.NET 8 在 2026 年 11 月停止支援，這個專案已經升級到 .NET 10（長期支援到 2028 年 11 月）。開 PowerShell：

```powershell
winget install Microsoft.DotNet.SDK.10
```

沒有 winget 的話，到 https://dotnet.microsoft.com/download/dotnet/10.0 下載 SDK 安裝檔。
裝完**重開 PowerShell**，確認：

```powershell
dotnet --list-sdks
```

看到 `10.0.xxx` 就好了。

### 2. 安裝 PostgreSQL

```powershell
winget install PostgreSQL.PostgreSQL.16
```

或到 https://www.postgresql.org/download/windows/ 下載安裝檔。安裝時會要你設 `postgres` 這個帳號的密碼，記下來。

接著把 PostgreSQL 的工具加進 PATH（才能用 `psql` 指令），路徑通常是：

```
C:\Program Files\PostgreSQL\16\bin
```

在「設定 › 系統 › 關於 › 進階系統設定 › 環境變數」裡，把它加進「Path」，然後重開 PowerShell，確認：

```powershell
psql --version
```

### 3. 建資料庫、放範例資料

在這個專案的資料夾開 PowerShell。Windows 的中文編碼容易出問題，先執行前兩行：

```powershell
chcp 65001
$env:PGCLIENTENCODING = "UTF8"

psql -U postgres -c "CREATE DATABASE pperp"
psql -U postgres -c "ALTER DATABASE pperp SET timezone TO 'Asia/Taipei'"
psql -U postgres -d pperp -v ON_ERROR_STOP=1 -f database\schema.sql
psql -U postgres -d pperp -v ON_ERROR_STOP=1 -f database\seed.sql
```

每次要回到乾淨的範例資料，就重跑最後兩行。已經有自己資料、不想重建的資料庫，跑 `database\upgrade-2026-12-23.sql` 補上新加的索引就好。`schema.sql` 會先刪掉整個 `pperp` schema 再重建，只能用在開發用的資料庫。

### 4. 設定連線字串

打開 `src\Pperp.Api\appsettings.Development.json`，把密碼改成你裝 PostgreSQL 時設的：

```json
"Pperp": "Host=localhost;Port=5432;Database=pperp;Username=postgres;Password=你的密碼;Search Path=pperp"
```

### 5. 啟動 API

```powershell
cd src\Pperp.Api
dotnet run
```

看到 `Now listening on: http://localhost:5080` 就成功了。

## 怎麼打 API

三種方式，挑一個順手的：

**方式一：Swagger（最簡單，只要瀏覽器）**

打開 http://localhost:5080/swagger 。先用 `/api/auth/login` 登入（例如 `{ "email": "warehouse@example.com", "password": "demo1234" }`），複製回應裡的 `token`，按右上角「Authorize」貼上。之後每支 API 點「Try it out」，填好 JSON 按「Execute」。要換角色，就再登入一次、重新 Authorize。

**方式二：api.http（推薦，請求會存成檔案）**

- VS Code：裝「REST Client」擴充，打開 `src\Pperp.Api\api.http`
- Visual Studio 2022：直接打開 `api.http`

每段上面會出現「Send Request」，點一下就送出。**先點最上面四個登入**（倉管、品檢、客服、主管），後面的請求會自動帶上對應的 token。檔案裡已經寫好 33 個範例，照順序點：收貨 → 上架 → 放掉預留 → 重新預留 → 預留失敗示範 → 出貨失敗示範 → 出貨成功 → 現貨商收貨進待檢區 → 待檢清單 → 判定失敗示範兩個 → 部分合格 → 上架合格的部分 → 退貨分兩次 → 報廢拆出的不合格子批 → 報廢失敗示範 → 再收一捲 → 判要烘烤 → 烘烤完成 → 重驗合格 → 客戶退貨（開單、收回、判烘烤）→ 烘完放行 → 再一張客戶退貨（可再賣＋報廢）→ 權限示範（403、401）→ 我是誰。

**方式三：PowerShell**

```powershell
# 先用客服登入，拿 token
$login = @{ email = "sales@example.com"; password = "demo1234" } | ConvertTo-Json
$token = (Invoke-RestMethod -Method Post -Uri http://localhost:5080/api/auth/login `
  -ContentType "application/json; charset=utf-8" -Body $login).token

# 帶著 token 打 API
$body = @{ soLineId = 9; lotId = 3 } | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri http://localhost:5080/api/reservations `
  -Headers @{ Authorization = "Bearer $token" } `
  -ContentType "application/json; charset=utf-8" -Body $body
```

這個例子會被擋下（R-0103 在隔離中），PowerShell 會把錯誤印出來。

### 範例請求

下面的請求都要帶 `Authorization: Bearer <token>`，操作人就是登入的人，所以內容裡不寫 `userId`。

收貨（範例資料的 PO8，1 捲電容）：

```json
POST /api/receipts
{
  "poId": 8,
  "warehouseId": 1,
  "lines": [
    { "poLineId": 11, "qty": 1, "supplierLotNo": "M2551B", "trackDateLabel": "2551" }
  ]
}
```

預留（不指定批，自動挑）：

```json
POST /api/reservations
{ "soLineId": 5 }
```

出貨（SO7，從 R-0102 拆零 500 顆）：

```json
POST /api/shipments
{
  "soId": 7,
  "carrier": "宅配通",
  "trackingNo": "T000000099",
  "packChecks": { "desiccant": true, "humidity_card": true, "vacuum_seal": true },
  "lines": [ { "reservationId": 9, "scannedCode": "R-0102" } ]
}
```

回應：

```json
{
  "shipmentId": 6,
  "shipmentCode": "SH-20261219-001",
  "soStatus": "shipped",
  "receivableAmount": 30000.00,
  "lines": [
    { "lotCode": "R-0102-2", "isSplit": true, "splitFromLotCode": "R-0102",
      "fromLocation": "A-01-01", "qtyBase": 500.0000 }
  ]
}
```

檢驗判定：部分合格（2,500 顆裡 2,000 顆合格，500 顆拆批隔離；想同時開退貨單草稿，把 `rejectAction` 改成 `return_to_supplier`）：

```json
POST /api/inspections/2/judge
{
  "result": "partial",
  "checklist": { "label": true, "appearance": true, "vacuum": true, "humidity_card": true },
  "reason": "其中兩盤真空袋破損",
  "passQtyBase": 2000,
  "rejectAction": "quarantine",
  "approverId": 6
}
```

回應：

```json
{
  "inspectionId": 2,
  "result": "partial",
  "lotCode": "LOT-20261219-002",
  "lotStatus": "available",
  "lotLocation": "待檢區",
  "qtyPassedBase": 2000,
  "qtyFailedBase": 500.0000,
  "rejectedLotCode": "LOT-20261219-002-1",
  "returnCode": null,
  "approvalId": 5,
  "nextStep": "合格的 2000 可以上架；不合格的 500 已拆到 LOT-20261219-002-1 放隔離區"
}
```

收貨的人自己驗（主管可以收貨也可以判定，但不能驗自己收的那一批）：

```json
POST /api/inspections/2/judge      ← 用收這批貨的主管登入
{ "result": "pass",
  "checklist": { "label": true, "appearance": true, "vacuum": true, "humidity_card": true } }

→ 409 { "code": "SAME_PERSON", "message": "收這批貨或送烘烤的人不能自己驗，請換另一位品檢判定" }
```

客戶退貨判定（行動電源可再賣、手機殼報廢）：

```json
POST /api/customer-returns/4/judge      ← 用品檢登入
{
  "approverId": 6,
  "lines": [
    { "returnLineId": 4, "disposition": "restock", "toLocationId": 14 },
    { "returnLineId": 5, "disposition": "scrap" }
  ]
}

→ 200 { "returnCode": "RMA-20261220-002", "status": "closed", "receivableCredit": 988.00, ... }
```

放行（品檢提出、主管簽核）：

```json
POST /api/lots/20/release      ← 用品檢登入
{ "approverId": 6, "reason": "烘烤後外觀與濕度卡正常", "toLocationId": 11 }

→ 200 { "lotCode": "R-0102-1-1", "qtyBase": 300.0000, "toLocation": "A-01-01", "lotStatus": "available", ... }
```

退貨給供應商，第一次只退 1,000 顆（範例資料的 RT-20261006-001）：

```json
POST /api/returns/2/ship
{
  "lines": [ { "returnLineId": 1, "qtyBase": 1000 } ],
  "note": "宅配通 T000000123"
}
```

回應：

```json
{
  "returnId": 2,
  "returnCode": "RT-20261006-001",
  "status": "partially_shipped",
  "payableCredit": 30000.00,
  "lines": [
    { "returnLineId": 1, "lotCode": "R-0103", "fromLocations": ["QRT"],
      "qtyBase": 1000, "remainingBase": 1500.0000, "lotStatus": "quarantined" }
  ],
  "nextStep": "還有沒退完的，下次再呼叫一次這支 API 退剩下的"
}
```

報廢隔離中的子批：

```json
POST /api/lots/18/scrap
{ "approverId": 6, "reason": "真空袋破損，腳位已氧化" }

→ 200 { "scrapCode": "SC-20261219-001", "lotCode": "LOT-20261219-002-1", "qtyBase": 500.0000,
        "fromLocations": ["QRT"], "lotStatus": "scrapped", "remainingInQuarantine": 0.0000, ... }
```

烘烤完成：

```json
POST /api/lots/19/bake
{ "hours": 24, "temperatureC": 125, "note": "烤箱 1 號" }

→ 200 { "lotCode": "LOT-20261219-003", "lotStatus": "pending_inspection", "newInspectionId": 4,
        "nextStep": "請另一位品檢重新判定：POST /api/inspections/4/judge" }
```

## 跑測試

測試會**刪掉再重建**測試資料庫，所以要另外開一個：

```powershell
psql -U postgres -c "CREATE DATABASE pperp_test"
```

預設連線是 `postgres / postgres`。密碼不一樣的話，先設環境變數：

```powershell
$env:PPERP_TEST_CONNECTION = "Host=localhost;Port=5432;Database=pperp_test;Username=postgres;Password=你的密碼;Search Path=pperp"
```

然後在專案根目錄：

```powershell
dotnet test
```

87 個測試，名稱都是中文，看名稱就知道在測什麼，例如：

- `兩張訂單同時搶最後的貨_只有一張成功`
- `拿錯捲_擋下而且什麼都沒改`
- `整捲只出一部分_自動拆零並扣庫存`
- `從收貨到出貨走一遍`
- `部分合格_拆出子批隔離_母批可以上架`
- `不能自己簽自己的判定`
- `烘烤後重驗還是不合格_隔離_再報廢`
- `排在退貨單上的貨不能報廢`
- `退貨分兩次出_狀態從部分已退到已退出_應付扣回_批退光變已用完`
- `部分放行_放行的量拆成子批_母批仍在隔離`
- `已拆封的拆零小包不能再賣_判烘烤_烘完由主管放行`
- `操作人以登入為準_請求裡寫別人的id沒用`
- `帳號停用後_手上的token馬上不能用`
- `一分鐘內登入太多次_先擋下來`

## 實測紀錄

2026-12-23 升級後在雲端的 Linux 環境實測：.NET SDK 10.0.116、PostgreSQL 16、Node.js 22。

- `dotnet test`：87 個測試全部通過（原本 76 個，加上安全防護 8 個、檢驗 3 個）。
- `npm test`（web）：44 個前端測試全部通過。
- 用正式環境模式啟動：還在用示範金鑰時拒絕啟動；換成自己的金鑰後正常，防護標頭都有，Swagger 關閉。

升級前的紀錄：

2026-12-20 在雲端的 Linux 環境實測：.NET SDK 8.0.134、PostgreSQL 16、Node.js 22。

- `dotnet test`：76 個測試全部通過（收貨 5、預留 7、出貨 6、檢驗 15、檢驗之後 16、放行 6、客戶退貨 8、登入與權限 7、畫面用的查詢 6）。
- `npm test`（web）：當時 41 個前端測試全部通過；`npm run build` 打包成功，打開 http://localhost:5080 是登入頁，登入、待檢清單、檢驗明細、主管名單都接上真的 API。
- 實際啟動 API，`api.http` 的 33 個範例請求（含登入）照順序跑完都照預期回應，跑完後庫存流水和餘額對得起來，Swagger 頁面正常。
- 還沒在 Windows 上實際跑過；上面的 Windows 步驟是照官方安裝方式寫的。

## 讀程式的建議順序

1. `Program.cs`：看 API 怎麼註冊，還有登入、權限怎麼設定。
2. `Shared/Auth.cs`：門禁卡怎麼做、誰能按哪些按鈕、密碼怎麼存。
3. `Features/Reservations/ReservationService.cs`：最短的一支，看「交易、鎖、檢查、寫入」的基本形狀。
4. `Features/Receiving/ReceivingService.cs`：一張單有很多行時怎麼處理。
5. `Features/Inspections/InspectionService.cs`：看「狀態寫 lot_events、數量寫 stock_moves」怎麼分開，還有拆批的三筆流水。
6. `Features/Lots/LotService.cs`、`Features/Returns/ReturnService.cs`：看共用的 `Shared/LotOps.cs` 怎麼被重複使用。
7. `Features/Shipping/ShippingService.cs`：最複雜，注意「先放掉預留，再扣庫存」的順序。
8. `tests/`：每個測試就是一個使用情境。

## 目前還沒做的

- **畫面還沒做的**：上架、收貨、退貨等其他流程的畫面；目前只有檢驗三頁。
- **登出與停用即時生效**：token 8 小時內有效；帳號停用後要等舊 token 過期，或之後加「黑名單」。
- **改密碼、帳號管理 API**：目前帳號只能直接改資料庫。
- **更細的權限**：現在是「角色 × 按鈕」，還沒做到「看不看得到成本」這種欄位層級。
- **退貨單結案**：供應商確認扣款後把退貨單改成 `closed` 的 API 還沒寫。
- **拆封後超過暴露時間自動轉「需烘烤」**：目前烘烤只接在進料檢驗後面。
- **部分出貨**：出貨一次出一整筆預留；要只出一部分，先放掉預留再預留較少的量。
- **換貨（退貨順便開新訂單）、盤點、調撥 API**。

## 授權

© 2026 EricChung24 保留所有權利。程式碼公開給大家看，但沒有授權任何人使用、複製、修改或散布；想使用請先聯絡作者取得同意。詳見 [LICENSE](LICENSE)。

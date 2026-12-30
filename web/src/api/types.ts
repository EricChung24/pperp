// 跟後端 API 對應的資料格式（欄位名稱和後端回傳的 JSON 一樣）

export interface User {
  id: number
  name: string
  email: string
  roles: string[]
}

export interface LoginResult {
  token: string
  expiresAt: string
  user: User
}

export interface PendingInspection {
  inspectionId: number
  lotCode: string
  itemCode: string
  itemName: string
  supplierName: string
  supplierLotNo: string | null
  trackDateLabel: string | null
  qtyBase: number
  uomName: string
  receiptCode: string
  receivedAt: string
  lotStatus: string
}

export interface ChecklistItem {
  code: string
  name: string
}

export interface InspectionDetail {
  inspectionId: number
  status: 'pending' | 'done'
  result: Result | null
  reason: string | null
  lotCode: string
  lotStatus: string
  itemCode: string
  itemName: string
  supplierName: string
  supplierLotNo: string | null
  trackDateLabel: string | null
  qtyBase: number
  uomName: string
  receiptCode: string
  receivedAt: string
  receivedByName: string | null
  inspectorName: string | null
  checklist: ChecklistItem[]
}

export interface Approver {
  id: number
  name: string
}

/** pass 合格、fail 不合格、partial 部分合格、bake 要先烘烤 */
export type Result = 'pass' | 'fail' | 'partial' | 'bake'
export type RejectAction = 'quarantine' | 'return_to_supplier'

export interface JudgeBody {
  result: Result
  checklist: Record<string, boolean>
  reason?: string
  passQtyBase?: number
  rejectAction?: RejectAction
  approverId?: number
}

export interface JudgeResult {
  inspectionId: number
  result: Result
  lotCode: string
  lotStatus: string
  lotLocation: string
  qtyPassedBase: number
  qtyFailedBase: number
  rejectedLotCode: string | null
  returnCode: string | null
  approvalId: number | null
  nextStep: string
}

/** 畫面只認得這幾個動作；真的 API 和假資料都照這個介面做 */
export interface Api {
  login(email: string, password: string): Promise<LoginResult>
  pending(): Promise<PendingInspection[]>
  inspection(id: number): Promise<InspectionDetail>
  approvers(): Promise<Approver[]>
  judge(id: number, body: JudgeBody): Promise<JudgeResult>
}

/** API 回的錯誤：{ code, message, details } */
export class ApiError extends Error {
  status: number
  code: string
  details?: unknown

  constructor(status: number, code: string, message: string, details?: unknown) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.code = code
    this.details = details
  }
}

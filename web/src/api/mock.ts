import {
  ApiError,
  type Api,
  type InspectionDetail,
  type JudgeBody,
  type JudgeResult,
  type LoginResult,
  type User,
} from './types'

/**
 * 假資料版的 API：不連後端，資料放在記憶體裡（重新整理就回到初始狀態）。
 * 規則和錯誤訊息照後端寫，讓預覽版和測試的行為跟真的一樣。
 */

const PASSWORD = 'demo1234'

const users: (User & { password: string })[] = [
  { id: 3, name: '陳倉管', email: 'warehouse@example.com', roles: ['warehouse'], password: PASSWORD },
  { id: 4, name: '黃品檢', email: 'qc@example.com', roles: ['qc'], password: PASSWORD },
  { id: 5, name: '張客服', email: 'sales@example.com', roles: ['sales'], password: PASSWORD },
  { id: 6, name: '李主管', email: 'manager@example.com', roles: ['manager'], password: PASSWORD },
]

const checklist = [
  { code: 'label', name: '標籤' },
  { code: 'appearance', name: '外觀' },
  { code: 'vacuum', name: '真空包裝' },
  { code: 'humidity_card', name: '濕度卡' },
]

type Row = InspectionDetail & { receivedById: number }

function seed(): Row[] {
  const base = {
    status: 'pending' as const,
    result: null,
    reason: null,
    lotStatus: 'pending_inspection',
    uomName: '顆',
    inspectorName: null,
    checklist,
  }
  return [
    {
      ...base, inspectionId: 2, lotCode: 'LOT-20261220-002', itemCode: 'STM32F103C8T6', itemName: '32 位元微控制器',
      supplierName: '速達現貨', supplierLotNo: 'BRK-2540A', trackDateLabel: '2540', qtyBase: 2500,
      receiptCode: 'RC-20261220-002', receivedAt: minutesAgo(6 * 60), receivedByName: '陳倉管', receivedById: 3,
    },
    {
      ...base, inspectionId: 3, lotCode: 'LOT-20261220-003', itemCode: 'GRM188R71H104', itemName: '積層陶瓷電容 0.1uF',
      supplierName: '速達現貨', supplierLotNo: 'BRK-2551C', trackDateLabel: '2551', qtyBase: 4000,
      receiptCode: 'RC-20261220-003', receivedAt: minutesAgo(90), receivedByName: '陳倉管', receivedById: 3,
    },
    {
      ...base, inspectionId: 4, lotCode: 'LOT-20261220-004', itemCode: 'STM32F103C8T6', itemName: '32 位元微控制器',
      supplierName: '速達現貨', supplierLotNo: 'BRK-2541B', trackDateLabel: '2541', qtyBase: 2500,
      receiptCode: 'RC-20261220-004', receivedAt: minutesAgo(25), receivedByName: '李主管', receivedById: 6,
    },
  ]
}

/** 假資料的收貨時間跟著現在算，預覽時才看得到「等很久了」和剛收進來的貨 */
function minutesAgo(min: number) {
  return new Date(Date.now() - min * 60000).toISOString()
}

export function createMockApi(getToken: () => string | null, delayMs = 250): Api {
  const rows = seed()
  let returnNo = 0
  let approvalNo = 4

  const wait = <T,>(value: T) => new Promise<T>((r) => setTimeout(() => r(value), delayMs))
  const fail = (status: number, code: string, message: string, details?: unknown) =>
    new Promise<never>((_, reject) => setTimeout(() => reject(new ApiError(status, code, message, details)), delayMs))

  function me() {
    const id = Number(getToken()?.replace('mock-', ''))
    const user = users.find((u) => u.id === id)
    if (!user) throw new ApiError(401, 'UNAUTHORIZED', '請先登入：在 Authorization 標頭帶上 Bearer token')
    return user
  }
  const strip = ({ receivedById: _, ...d }: Row): InspectionDetail => d

  return {
    login(email, password) {
      const user = users.find((u) => u.email === email.trim().toLowerCase())
      if (!user || user.password !== password) return fail(401, 'LOGIN_FAILED', '帳號或密碼錯誤')
      const { password: _, ...u } = user
      const result: LoginResult = { token: `mock-${u.id}`, expiresAt: new Date(Date.now() + 8 * 3600e3).toISOString(), user: u }
      return wait(result)
    },

    pending() {
      try {
        const u = me()
        if (!u.roles.some((r) => ['warehouse', 'qc', 'manager'].includes(r)))
          return fail(403, 'FORBIDDEN', '你的角色不能做這件事')
      } catch (e) {
        return Promise.reject(e)
      }
      return wait(
        rows.filter((r) => r.status === 'pending').map((r) => ({
          inspectionId: r.inspectionId, lotCode: r.lotCode, itemCode: r.itemCode, itemName: r.itemName,
          supplierName: r.supplierName, supplierLotNo: r.supplierLotNo, trackDateLabel: r.trackDateLabel,
          qtyBase: r.qtyBase, uomName: r.uomName, receiptCode: r.receiptCode, receivedAt: r.receivedAt, lotStatus: r.lotStatus,
        })),
      )
    },

    inspection(id) {
      try { me() } catch (e) { return Promise.reject(e) }
      const row = rows.find((r) => r.inspectionId === id)
      return row ? wait(strip(row)) : fail(404, 'NOT_FOUND', `找不到檢驗記錄 ${id}`)
    },

    approvers() {
      let u: User
      try { u = me() } catch (e) { return Promise.reject(e) }
      return wait(users.filter((x) => x.roles.includes('manager') && x.id !== u.id).map((x) => ({ id: x.id, name: x.name })))
    },

    judge(id, body: JudgeBody) {
      let u: User
      try { u = me() } catch (e) { return Promise.reject(e) }
      if (!u.roles.some((r) => r === 'qc' || r === 'manager')) return fail(403, 'FORBIDDEN', '你的角色不能做這件事')

      const row = rows.find((r) => r.inspectionId === id)
      if (!row) return fail(404, 'NOT_FOUND', `找不到檢驗記錄 ${id}`)
      const { result } = body
      if (result !== 'pass' && !body.reason?.trim()) return fail(400, 'REASON_REQUIRED', '不是合格的話，一定要寫判定原因')
      if (row.status !== 'pending') return fail(409, 'ALREADY_JUDGED', `${row.lotCode} 已經判定過了，不能再判一次`)
      if (row.receivedById === u.id) return fail(409, 'SAME_PERSON', '收這批貨或送烘烤的人不能自己驗，請換另一位品檢判定')

      const missing = row.checklist.filter((c) => !(c.code in body.checklist))
      if (missing.length) return fail(422, 'CHECKLIST_INCOMPLETE', `檢查表還沒填完：${missing.map((c) => c.name).join('、')}`)
      const failed = row.checklist.filter((c) => body.checklist[c.code] === false)
      if (result === 'pass' && failed.length)
        return fail(422, 'CHECKLIST_FAILED', `有項目沒通過，不能判合格：${failed.map((c) => c.name).join('、')}`)

      let approvalId: number | null = null
      if (result === 'fail' || result === 'partial') {
        if (body.approverId == null) return fail(400, 'APPROVAL_REQUIRED', '判定要主管一起簽核（請帶 approverId）')
        if (body.approverId === u.id) return fail(409, 'SELF_APPROVAL', '不能自己簽自己的判定，請找另一位主管簽核')
        if (!users.find((x) => x.id === body.approverId)?.roles.includes('manager'))
          return fail(403, 'NOT_APPROVER', '簽核要由主管來簽')
        approvalId = ++approvalNo
      }

      let passed = 0
      let failedQty = 0
      let rejected: string | null = null
      if (result === 'pass') passed = row.qtyBase
      if (result === 'fail') { failedQty = row.qtyBase; rejected = row.lotCode }
      if (result === 'partial') {
        const q = body.passQtyBase ?? 0
        if (!(q > 0 && q < row.qtyBase))
          return fail(400, 'BAD_PASS_QTY', `部分合格要寫合格的數量，而且要大於 0、小於這一批的 ${row.qtyBase}`)
        passed = q
        failedQty = row.qtyBase - q
        rejected = `${row.lotCode}-1`
      }
      const returnCode = failedQty > 0 && body.rejectAction === 'return_to_supplier'
        ? `RT-20261220-${String(++returnNo).padStart(3, '0')}` : null

      row.status = 'done'
      row.result = result
      row.reason = body.reason ?? null
      row.inspectorName = u.name
      row.lotStatus = result === 'fail' ? 'quarantined' : result === 'bake' ? 'needs_bake' : 'available'

      const out: JudgeResult = {
        inspectionId: id, result, lotCode: row.lotCode, lotStatus: row.lotStatus,
        lotLocation: result === 'fail' ? '隔離區' : '待檢區',
        qtyPassedBase: passed, qtyFailedBase: failedQty,
        rejectedLotCode: result === 'partial' ? rejected : null,
        returnCode, approvalId, nextStep: '',
      }
      return wait(out)
    },
  }
}

// 數字、時間、狀態的顯示方式

export const qty = (n: number) => Number(n).toLocaleString('zh-TW', { maximumFractionDigits: 4 })

const pad = (x: number) => String(x).padStart(2, '0')

/** 12/20 09:38 */
export function when(iso: string) {
  const d = new Date(iso)
  return `${d.getMonth() + 1}/${d.getDate()} ${pad(d.getHours())}:${pad(d.getMinutes())}`
}

/** 09:38 */
export const clock = (d: Date) => `${pad(d.getHours())}:${pad(d.getMinutes())}`

/** 剛剛、12 分鐘前、3 小時前，超過一天就顯示日期 */
export function ago(iso: string, now = Date.now()) {
  const min = Math.floor((now - new Date(iso).getTime()) / 60000)
  if (min < 1) return '剛剛'
  if (min < 60) return `${min} 分鐘前`
  const h = Math.floor(min / 60)
  if (h < 24) return `${h} 小時前`
  return when(iso)
}

/** 等超過幾小時要提醒 */
export const waitedHours = (iso: string, now = Date.now()) => (now - new Date(iso).getTime()) / 3600e3

export const resultName: Record<string, string> = {
  pass: '合格',
  fail: '不合格',
  partial: '部分合格',
  bake: '要先烘烤',
}

export const roleName: Record<string, string> = {
  warehouse: '倉管',
  qc: '品檢',
  sales: '客服',
  manager: '主管',
  purchaser: '採購',
  accountant: '會計',
  admin: '系統管理員',
}

/** 名字的第一個字，當頭像 */
export const initial = (name: string) => Array.from(name.trim())[0] ?? '?'

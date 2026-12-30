import type { LoginResult, User } from './api/types'

/**
 * 登入狀態：token 和使用者，存在瀏覽器的 localStorage，重新整理不用重登。
 * 有些環境不讓用 localStorage（例如嵌在別的網頁裡），那就只放在記憶體。
 */
const KEY = 'pperp.session'

export interface Session {
  token: string
  expiresAt: string
  user: User
}

let memory: Session | null = null

export function loadSession(): Session | null {
  let s: Session | null
  try {
    const raw = localStorage.getItem(KEY)
    s = raw ? (JSON.parse(raw) as Session) : null
  } catch {
    s = memory // 不能用 localStorage 時，用記憶體裡的
  }
  // 存的東西壞掉（少了欄位、被手動改過）就當作沒登入，不要讓畫面當掉
  const valid =
    !!s && typeof s.token === 'string' && typeof s.expiresAt === 'string' &&
    !!s.user && typeof s.user.name === 'string' && Array.isArray(s.user.roles)
  if (s && !valid) {
    clearSession()
    return null
  }
  if (s && !(new Date(s.expiresAt).getTime() > Date.now())) {
    clearSession()
    return null
  }
  return s
}

export function saveSession(r: LoginResult): Session {
  memory = { token: r.token, expiresAt: r.expiresAt, user: r.user }
  try {
    localStorage.setItem(KEY, JSON.stringify(memory))
  } catch {
    /* 存不了就只放記憶體 */
  }
  return memory
}

export function clearSession() {
  memory = null
  try {
    localStorage.removeItem(KEY)
  } catch {
    /* 忽略 */
  }
}

/** 品檢和主管可以判定；倉管只能看 */
export const canJudge = (u: User) => u.roles.some((r) => r === 'qc' || r === 'manager')
export const canViewInspections = (u: User) => u.roles.some((r) => ['warehouse', 'qc', 'manager'].includes(r))

import { ApiError, type Api } from './types'

/**
 * 真的 API：用 fetch 打後端。
 * getToken 拿目前登入的 token；token 失效（401）時呼叫 onUnauthorized，讓畫面回到登入頁。
 */
export function createHttpApi(
  getToken: () => string | null,
  /** message：伺服器說的原因（例如帳號已停用）；沒有就是一般的登入過期 */
  onUnauthorized: (message?: string) => void,
  base = '',
): Api {
  async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
    const headers: Record<string, string> = { Accept: 'application/json' }
    if (body !== undefined) headers['Content-Type'] = 'application/json'
    const token = getToken()
    if (token) headers.Authorization = `Bearer ${token}`

    let res: Response
    try {
      res = await fetch(base + path, {
        method,
        headers,
        body: body === undefined ? undefined : JSON.stringify(body),
      })
    } catch {
      throw new ApiError(0, 'NETWORK', '連不上伺服器，請確認 API 有在跑')
    }

    if (!res.ok) {
      let data: { code?: string; message?: string; details?: unknown } | undefined
      try {
        data = await res.json()
      } catch {
        data = undefined
      }
      if (res.status === 401 && path !== '/api/auth/login')
        onUnauthorized(data?.code === 'ACCOUNT_DISABLED' ? data.message : undefined)
      throw new ApiError(
        res.status,
        data?.code ?? `HTTP_${res.status}`,
        data?.message ?? `伺服器回應 ${res.status}`,
        data?.details,
      )
    }
    return (await res.json()) as T
  }

  return {
    login: (email, password) => request('POST', '/api/auth/login', { email, password }),
    pending: () => request('GET', '/api/inspections/pending'),
    inspection: (id) => request('GET', `/api/inspections/${id}`),
    approvers: () => request('GET', '/api/users/approvers'),
    judge: (id, body) => request('POST', `/api/inspections/${id}/judge`, body),
  }
}

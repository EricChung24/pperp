import { createHttpApi } from '../api/http'
import { ApiError } from '../api/types'

function reply(status: number, body: unknown) {
  return Promise.resolve(new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } }))
}

describe('連真的 API', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('每個請求都帶上登入的 token', async () => {
    const fetchMock = vi.fn(() => reply(200, []))
    vi.stubGlobal('fetch', fetchMock)
    await createHttpApi(() => 'abc', () => {}).pending()

    const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit]
    expect(url).toBe('/api/inspections/pending')
    expect((init.headers as Record<string, string>).Authorization).toBe('Bearer abc')
  })

  it('判定送出 JSON 到正確的網址', async () => {
    const fetchMock = vi.fn(() => reply(200, { result: 'pass' }))
    vi.stubGlobal('fetch', fetchMock)
    await createHttpApi(() => 't', () => {}).judge(7, { result: 'pass', checklist: { label: true } })

    const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit]
    expect(url).toBe('/api/inspections/7/judge')
    expect(init.method).toBe('POST')
    expect(JSON.parse(init.body as string)).toEqual({ result: 'pass', checklist: { label: true } })
  })

  it('錯誤回應轉成 ApiError，帶 code 和中文訊息', async () => {
    vi.stubGlobal('fetch', vi.fn(() => reply(409, { code: 'SAME_PERSON', message: '不能自己驗' })))
    const err = await createHttpApi(() => 't', () => {}).judge(1, { result: 'pass', checklist: {} }).catch((e) => e)

    expect(err).toBeInstanceOf(ApiError)
    expect(err.code).toBe('SAME_PERSON')
    expect(err.message).toBe('不能自己驗')
  })

  it('token 失效（401）會通知畫面回登入頁；登入本身失敗則不會', async () => {
    vi.stubGlobal('fetch', vi.fn(() => reply(401, { code: 'UNAUTHORIZED', message: '請先登入' })))
    const onOut = vi.fn()
    const api = createHttpApi(() => 't', onOut)

    await api.pending().catch(() => {})
    expect(onOut).toHaveBeenCalledTimes(1)
    await api.login('a', 'b').catch(() => {})
    expect(onOut).toHaveBeenCalledTimes(1)
  })

  it('連不上伺服器時給看得懂的訊息', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.reject(new TypeError('Failed to fetch'))))
    const err = await createHttpApi(() => null, () => {}).pending().catch((e) => e)
    expect(err.message).toContain('連不上伺服器')
  })
})

describe('帳號停用', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('伺服器說帳號已停用時，把原因交給畫面', async () => {
    vi.stubGlobal('fetch', vi.fn(() => reply(401, { code: 'ACCOUNT_DISABLED', message: '這個帳號已停用，請找管理員' })))
    const reasons: (string | undefined)[] = []
    const api = createHttpApi(() => 'token', (m) => reasons.push(m))
    await expect(api.pending()).rejects.toMatchObject({ code: 'ACCOUNT_DISABLED' })
    expect(reasons).toEqual(['這個帳號已停用，請找管理員'])
  })
})

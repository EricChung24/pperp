import { useRef, useState, type FormEvent } from 'react'
import { ApiError, type Api, type LoginResult } from '../api/types'
import { Avatar, Banner, Group, Icon } from '../components/ui'

// 範例帳號，點一下就填好（密碼都是 demo1234）
const DEMO = [
  { email: 'qc@example.com', who: '黃品檢', role: '品檢，可以判定' },
  { email: 'manager@example.com', who: '李主管', role: '主管，可以判定和簽核' },
  { email: 'warehouse@example.com', who: '陳倉管', role: '倉管，只能查看' },
]

export function Login(props: { api: Api; notice?: string | null; onLogin: (r: LoginResult) => void }) {
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')
  const [reveal, setReveal] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [shake, setShake] = useState(0)
  const pwd = useRef<HTMLInputElement>(null)

  async function submit(e: FormEvent) {
    e.preventDefault()
    if (!email.trim() || !password) {
      setError('請輸入 email 和密碼')
      setShake((n) => n + 1)
      return
    }
    setBusy(true)
    setError(null)
    try {
      props.onLogin(await props.api.login(email.trim(), password))
    } catch (err) {
      setError(err instanceof ApiError ? err.message : '登入失敗，請再試一次')
      setShake((n) => n + 1)
    } finally {
      setBusy(false)
    }
  }

  const fill = (mail: string) => {
    setEmail(mail)
    setPassword('demo1234')
    setError(null)
  }

  return (
    <main className="page login">
      <div className="brand">
        <span className="appicon" aria-hidden="true">
          <Icon name="check" />
        </span>
        <h1>PPERP 檢驗</h1>
        <p className="intro-s">登入後查看待檢的貨，逐項檢查並判定。</p>
      </div>

      {props.notice && <Banner tone="warn">{props.notice}</Banner>}
      {error && (
        <div key={shake} className="shake">
          <Banner tone="bad">{error}</Banner>
        </div>
      )}

      <form className="card form" onSubmit={submit} noValidate>
        <label className="input-field">
          <span className="input-l">Email</span>
          <input
            id="email"
            className="input"
            type="email"
            autoComplete="username"
            autoCapitalize="none"
            autoCorrect="off"
            spellCheck={false}
            inputMode="email"
            enterKeyHint="next"
            placeholder="name@example.com"
            aria-invalid={!!error && !email.trim()}
            value={email}
            onChange={(e) => setEmail(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === 'Enter') {
                e.preventDefault()
                pwd.current?.focus()
              }
            }}
          />
        </label>
        <label className="input-field">
          <span className="input-l">密碼</span>
          <span className="input-wrap">
            <input
              ref={pwd}
              id="password"
              className="input"
              type={reveal ? 'text' : 'password'}
              autoComplete="current-password"
              enterKeyHint="go"
              placeholder="輸入密碼"
              aria-invalid={!!error && !password}
              value={password}
              onChange={(e) => setPassword(e.target.value)}
            />
            <button
              type="button"
              className="input-btn"
              aria-label={reveal ? '隱藏密碼' : '顯示密碼'}
              aria-pressed={reveal}
              onClick={() => setReveal((v) => !v)}
            >
              <Icon name={reveal ? 'eyeOff' : 'eye'} />
            </button>
          </span>
        </label>
        <button type="submit" className="btn" disabled={busy}>
          {busy ? '登入中…' : '登入'}
        </button>
      </form>

      <Group header="示範帳號" footer="密碼都是 demo1234，點一下就幫你填好。">
        {DEMO.map((d) => (
          <button key={d.email} type="button" className="row row-btn person" onClick={() => fill(d.email)}>
            <Avatar name={d.who} />
            <span className="person-t">
              {d.who}
              <small>{d.role}</small>
            </span>
            <span className="go" aria-hidden="true" />
          </button>
        ))}
      </Group>
    </main>
  )
}

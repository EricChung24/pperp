import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import type { Api, LoginResult } from './api/types'
import { Banner, useWide } from './components/ui'
import { Judge } from './pages/Judge'
import { Login } from './pages/Login'
import { Pending, clearPendingCache } from './pages/Pending'
import { canViewInspections, clearSession, loadSession, saveSession, type Session } from './session'

/**
 * 三頁：登入（#login）、待檢清單（#pending）、檢驗判定（#inspection-12）。
 * 用網址的 # 切頁，iPhone 的返回手勢也能用。
 */
type Route = { page: 'login' } | { page: 'pending' } | { page: 'inspection'; id: number }

function parse(hash: string): Route {
  const m = /^#inspection-(\d+)$/.exec(hash)
  if (m) return { page: 'inspection', id: Number(m[1]) }
  if (hash === '#login') return { page: 'login' }
  return { page: 'pending' }
}

export type MakeApi = (getToken: () => string | null, onUnauthorized: (message?: string) => void) => Api

export default function App(props: { makeApi: MakeApi; demo?: boolean }) {
  const [session, setSession] = useState<Session | null>(loadSession)
  const [route, setRoute] = useState<Route>(() => parse(location.hash))
  const [notice, setNotice] = useState<string | null>(null)
  const [reloadKey, setReloadKey] = useState(0)
  const wide = useWide()
  const token = useRef(session?.token ?? null)
  token.current = session?.token ?? null

  const logout = useCallback((message?: string) => {
    clearSession()
    clearPendingCache()
    setSession(null)
    setNotice(message ?? null)
    location.hash = '#login'
  }, [])

  const api = useMemo(
    () => props.makeApi(() => token.current, (message) => logout(message ?? '登入已過期，請重新登入')),
    // makeApi 只用一次
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [],
  )

  // 離開待檢清單時記住捲到哪，返回時捲回原處（跟 iPhone 的清單一樣）
  const routeRef = useRef(route)
  routeRef.current = route
  const listY = useRef(0)
  const remember = () => {
    if (routeRef.current.page === 'pending') listY.current = scrollY
  }

  useEffect(() => {
    const onHash = () => {
      remember()
      setRoute(parse(location.hash))
    }
    addEventListener('hashchange', onHash)
    return () => removeEventListener('hashchange', onHash)
  }, [])

  const go = (hash: string) => {
    remember()
    if (location.hash === hash) setRoute(parse(hash))
    else location.hash = hash
  }

  function onLogin(r: LoginResult) {
    token.current = r.token
    clearPendingCache()
    listY.current = 0
    setSession(saveSession(r))
    setNotice(null)
    go('#pending')
  }

  let screen
  if (!session || route.page === 'login') {
    screen = <Login api={api} notice={notice} onLogin={onLogin} />
  } else if (!canViewInspections(session.user)) {
    screen = (
      <main className="page">
        <Banner tone="bad" title="這裡是品檢和倉管用的畫面" action={{ label: '換個身份登入', onClick: () => logout() }}>
          {session.user.name}，你的角色沒有檢驗相關的畫面。
        </Banner>
      </main>
    )
  } else if (wide) {
    // 電腦版：左邊清單、右邊判定，同一頁不換頁
    const id = route.page === 'inspection' ? route.id : null
    screen = (
      <Pending
        api={api}
        user={session.user}
        onOpen={(n) => go(`#inspection-${n}`)}
        onLogout={() => logout()}
        split
        selectedId={id}
        reloadKey={reloadKey}
        detail={
          id === null ? null : (
            <Judge
              key={id}
              api={api}
              user={session.user}
              id={id}
              embedded
              onBack={() => go('#pending')}
              onOpen={(n) => go(`#inspection-${n}`)}
              onSwitchUser={() => logout()}
              onJudged={() => setReloadKey((k) => k + 1)}
            />
          )
        }
      />
    )
  } else if (route.page === 'inspection') {
    screen = (
      <Judge
        key={route.id}
        api={api}
        user={session.user}
        id={route.id}
        onBack={() => go('#pending')}
        onOpen={(id) => go(`#inspection-${id}`)}
        onSwitchUser={() => logout()}
      />
    )
  } else {
    screen = <Pending api={api} user={session.user} onOpen={(id) => go(`#inspection-${id}`)} onLogout={() => logout()} />
  }

  // 換頁：新的一頁從右邊推進來；返回清單時從左邊推進來，並捲回剛剛的位置。
  // 第一次打開網頁不做動畫。
  const pageKey = !session || route.page === 'login'
    ? 'login'
    : wide
      ? 'work'
      : route.page === 'inspection' ? `inspection-${route.id}` : route.page
  const depth = pageKey.startsWith('inspection') ? 1 : 0
  const lastDepth = useRef(depth)
  const motion = useRef<{ key: string | null; dir: 'still' | 'push' | 'pop' }>({ key: null, dir: 'still' })
  if (motion.current.key !== pageKey) {
    // 只有換頁的那一次決定方向；同一頁裡重新畫面不會再播一次動畫
    const dir = motion.current.key === null ? 'still' : depth >= lastDepth.current ? 'push' : 'pop'
    motion.current = { key: pageKey, dir }
  }
  const direction = motion.current.dir
  useEffect(() => {
    const back = direction === 'pop' && pageKey === 'pending'
    lastDepth.current = depth
    scrollTo({ top: back ? listY.current : 0 })
  }, [pageKey, depth, direction])

  // 分頁標題：瀏覽器分頁和旁白會唸出現在在哪一頁
  useEffect(() => {
    const name = pageKey === 'login' ? '登入' : route.page === 'inspection' ? '檢驗判定' : '待檢清單'
    document.title = `${name} · PPERP 檢驗`
  }, [pageKey, route.page])

  return (
    <>
      {props.demo && <p className="demo">示範資料，不會存檔；重新整理就回到一開始。</p>}
      <div key={pageKey} className={`screen ${direction}`}>{screen}</div>
    </>
  )
}

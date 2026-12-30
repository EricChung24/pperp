import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { ApiError, type Api, type PendingInspection, type User } from '../api/types'
import {
  ActionSheet, Badge, Banner, EmptyState, ErrorCard, Group, Icon, LargeTitle, NavBar, OfflineBar, Sheet, Skeleton,
  useOnline, useScrolled,
} from '../components/ui'
import { ago, clock, qty, roleName, waitedHours } from '../format'
import { canJudge } from '../session'

const PULL_TRIGGER = 64
const LATE_HOURS = 4

/**
 * 上一次讀到的清單（同一個人）。從判定頁按返回時先把它畫出來，
 * 再在背景更新，畫面不會閃一下骨架，捲動位置也回得去。
 */
let cache: { userId: number; rows: PendingInspection[]; at: Date } | null = null

/** 登入、登出時清掉 */
export function clearPendingCache() {
  cache = null
}

/** 判定完的那批從暫存拿掉，返回清單時就不會先閃出來 */
export function forgetPending(inspectionId: number) {
  if (cache) cache = { ...cache, rows: cache.rows.filter((r) => r.inspectionId !== inspectionId) }
}

type Filter = 'all' | 'late' | 'today'

const isToday = (iso: string, now = new Date()) => new Date(iso).toDateString() === now.toDateString()

/**
 * 待檢清單。
 * 手機：大標題 → 數字看板 → 搜尋 → 兩行的清單，點一批進到判定頁。
 * 電腦（960px 以上）：同一頁左邊清單、右邊直接判定（split），不用換頁。
 */
export function Pending(props: {
  api: Api
  user: User
  onOpen: (id: number) => void
  onLogout: () => void
  /** 電腦版：右邊要放的明細（判定畫面）；沒選的時候是 null */
  detail?: ReactNode
  split?: boolean
  selectedId?: number | null
  /** 這個數字變了就重新讀清單（例如右邊剛判定完） */
  reloadKey?: number
}) {
  const cached = cache?.userId === props.user.id ? cache : null
  const [rows, setRows] = useState<PendingInspection[] | null>(cached?.rows ?? null)
  const [error, setError] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)
  const [updatedAt, setUpdatedAt] = useState<Date | null>(cached?.at ?? null)
  const [query, setQuery] = useState('')
  const [filter, setFilter] = useState<Filter>('all')
  const [account, setAccount] = useState(false)
  const [help, setHelp] = useState(false)
  const scrolled = useScrolled()
  const online = useOnline()

  const load = useCallback(async () => {
    setLoading(true)
    setError(null)
    try {
      const list = await props.api.pending()
      const at = new Date()
      setRows(list)
      setUpdatedAt(at)
      cache = { userId: props.user.id, rows: list, at }
    } catch (e) {
      setError(e instanceof ApiError ? e.message : '讀取失敗，請再試一次')
    } finally {
      setLoading(false)
    }
  }, [props.api, props.user.id])

  useEffect(() => {
    load()
  }, [load, props.reloadKey])

  const pull = usePullToRefresh(load, loading)

  const shown = useMemo(() => {
    const q = query.trim().toLowerCase()
    if (!rows) return rows
    return rows
      .filter((r) => filter === 'all' || (filter === 'late' ? waitedHours(r.receivedAt) >= LATE_HOURS : isToday(r.receivedAt)))
      .filter(
        (r) =>
          !q ||
          [r.itemName, r.itemCode, r.lotCode, r.supplierName, r.supplierLotNo ?? ''].some((s) => s.toLowerCase().includes(q)),
      )
  }, [rows, query, filter])

  const lateCount = rows?.filter((r) => waitedHours(r.receivedAt) >= LATE_HOURS).length ?? 0
  const todayCount = rows?.filter((r) => isToday(r.receivedAt)).length ?? 0

  const judge = canJudge(props.user)
  const roles = props.user.roles.map((r) => roleName[r] ?? r).join('、')
  const closeAccount = useCallback(() => setAccount(false), [])
  const closeHelp = useCallback(() => setHelp(false), [])

  const sub = rows === null
    ? '正在讀取現貨商送來、還沒判定的貨。'
    : rows.length === 0
      ? '沒有等著判定的貨。'
      : `${rows.length} 批等${judge ? '你' : '品檢'}判定`

  return (
    <>
      <NavBar
        title="待檢清單"
        showTitle={scrolled}
        brand
        action={
          <button type="button" className="nav-btn who" aria-label="帳號" onClick={() => setAccount(true)}>
            {props.user.name}
          </button>
        }
      />

      <div className="ptr" style={{ height: pull.distance }} aria-hidden={pull.distance === 0}>
        {pull.distance > 0 && (pull.distance >= PULL_TRIGGER ? '放開就更新' : '下拉重新整理')}
      </div>

      {!online && <OfflineBar>目前離線。連上網路前，清單不會更新，判定也送不出去。</OfflineBar>}

      <main className={`page ${props.split ? 'wide' : ''}`} aria-busy={loading}>
        <LargeTitle title="待檢清單" sub={sub} onHelp={() => setHelp(true)} />

        {!judge && <Banner tone="info">你的角色只能查看，判定要由品檢或主管來做。</Banner>}

        {error && rows === null && <ErrorCard title="讀不到待檢清單" message={error} onRetry={load} />}
        {error && rows !== null && <ErrorCard title="更新失敗" message={error} onRetry={load} />}

        {rows && rows.length > 0 && (
          <Kpis
            items={[
              { key: 'all', label: judge ? '等你判定' : '等品檢判定', value: rows.length, unit: '批' },
              { key: 'late', label: `等超過 ${LATE_HOURS} 小時`, value: lateCount, unit: '批', risk: true, zero: `沒有等超過 ${LATE_HOURS} 小時的貨` },
              { key: 'today', label: '今天收進來', value: todayCount, unit: '批', zero: '今天還沒有新收的貨' },
            ]}
            active={filter}
            onPick={(k) => setFilter((f) => (f === k && k !== 'all' ? 'all' : (k as Filter)))}
          />
        )}

        <div className={props.split ? 'split' : 'stack-20'}>
          <section className="split-l" aria-label="待檢的貨">
            {rows && rows.length > 0 && (
              <label className="search">
                <Icon name="search" />
                <span className="vh">搜尋</span>
                <input
                  id="search"
                  type="search"
                  enterKeyHint="search"
                  placeholder="品名、批號、供應商"
                  value={query}
                  onChange={(e) => setQuery(e.target.value)}
                />
                {query && (
                  <button type="button" className="search-x" aria-label="清除搜尋" onClick={() => setQuery('')}>
                    <Icon name="close" />
                  </button>
                )}
              </label>
            )}

            {rows === null && !error && <Skeleton rows={3} label="讀取待檢清單" />}

            {rows && rows.length === 0 && (
              <EmptyState
                text="目前沒有待檢的貨。現貨商的貨收進來後，會出現在這裡。"
                action={{ label: '重新整理', onClick: load }}
              />
            )}

            {shown && rows && rows.length > 0 && shown.length === 0 && (
              query.trim()
                ? <EmptyState icon="search" text={`找不到「${query.trim()}」，換個品名、批號或供應商試試。`} />
                : <EmptyState text="這個條件下沒有貨。點上面的數字可以看全部。" />
            )}

            {shown && shown.length > 0 && (
              <Group>
                {shown.map((r) => {
                  const late = waitedHours(r.receivedAt) >= LATE_HOURS
                  const current = props.selectedId === r.inspectionId
                  return (
                    <button
                      key={r.inspectionId}
                      type="button"
                      className={`item ${current ? 'current' : ''}`}
                      aria-current={current ? 'true' : undefined}
                      onClick={() => props.onOpen(r.inspectionId)}
                    >
                      <span className="item-main">
                        <span className="item-t">
                          <b>{r.itemName}</b>
                          <span className="qty">{qty(r.qtyBase)} {r.uomName}</span>
                        </span>
                        <span className="item-s">
                          <span>{r.lotCode} · {r.supplierName}</span>
                          <span className="item-when">
                            {' · '}收貨 {ago(r.receivedAt)}
                            {r.trackDateLabel && <span className="item-dc"> · Date Code {r.trackDateLabel}</span>}
                          </span>
                          {late && <> <Badge tone="warn">等很久了</Badge></>}
                        </span>
                      </span>
                      <span className="go" aria-hidden="true" />
                    </button>
                  )
                })}
              </Group>
            )}

            {updatedAt && (
              <p className="foot">
                {loading ? '更新中…' : `更新於 ${clock(updatedAt)}`}
                <button type="button" className="link" onClick={load} disabled={loading}>重新整理</button>
              </p>
            )}
          </section>

          {props.split && (
            <section className="split-r" aria-label="判定">
              {props.detail ?? (
                <div className="card">
                  <EmptyState text="點左邊一批貨，就在這裡逐項檢查和判定。" />
                </div>
              )}
            </section>
          )}
        </div>
      </main>

      <ActionSheet
        open={account}
        title={props.user.name}
        message={`${roles} · ${props.user.email}`}
        action={{ label: '登出', tone: 'bad', onClick: props.onLogout }}
        onClose={closeAccount}
      />

      <Sheet open={help} title="待檢清單怎麼用" onClose={closeHelp}>
        <div className="card prose">
          <p>向現貨商買的貨，收進來會先放在待檢區，不能賣也不能上架。這裡列出還沒判定的每一批，最早收的在最上面。</p>
          <p>點一批進去，逐項檢查後判定合格、不合格、部分合格或要烘烤。收超過 {LATE_HOURS} 小時還沒判的，會標「等很久了」。</p>
          <p>在清單最上面往下拉，可以重新整理。</p>
        </div>
      </Sheet>
    </>
  )
}

/** 在最上面往下拉：拉超過一段距離放開就重新整理（只在觸控螢幕） */
function usePullToRefresh(onRefresh: () => void, busy: boolean) {
  const [distance, setDistance] = useState(0)
  const start = useRef<number | null>(null)
  const dist = useRef(0)

  useEffect(() => {
    const down = (e: TouchEvent) => {
      start.current = scrollY <= 0 && !busy ? e.touches[0].clientY : null
    }
    const move = (e: TouchEvent) => {
      if (start.current === null) return
      const dy = e.touches[0].clientY - start.current
      dist.current = dy > 0 ? Math.min(dy * 0.5, 96) : 0
      setDistance(dist.current)
    }
    const up = () => {
      if (start.current !== null && dist.current >= PULL_TRIGGER) onRefresh()
      start.current = null
      dist.current = 0
      setDistance(0)
    }
    addEventListener('touchstart', down, { passive: true })
    addEventListener('touchmove', move, { passive: true })
    addEventListener('touchend', up)
    addEventListener('touchcancel', up)
    return () => {
      removeEventListener('touchstart', down)
      removeEventListener('touchmove', move)
      removeEventListener('touchend', up)
      removeEventListener('touchcancel', up)
    }
  }, [onRefresh, busy])

  return { distance }
}

/**
 * 數字看板：一格一個數字（深綠；有風險的紅色），下面灰字標籤；整格可以點，點了就篩選清單。
 * 是 0 的不佔格子，收成一句話。
 */
function Kpis(props: {
  items: { key: string; label: string; value: number; unit: string; risk?: boolean; zero?: string }[]
  active: string
  onPick: (key: string) => void
}) {
  const shown = props.items.filter((i) => i.value > 0)
  const zeros = props.items.filter((i) => i.value === 0 && i.zero).map((i) => i.zero)
  return (
    <div className="kpis-wrap">
      <div className="kpis" role="group" aria-label="待檢數字">
        {shown.map((i) => (
          <button
            key={i.key}
            type="button"
            className={`kpi ${i.risk ? 'risk' : ''}`}
            aria-pressed={props.active === i.key}
            onClick={() => props.onPick(i.key)}
          >
            <b>{qty(i.value)}<small> {i.unit}</small></b>
            <span>{i.label}</span>
          </button>
        ))}
      </div>
      {zeros.length > 0 && <p className="kpi-zero">{zeros.join('；')}。</p>}
    </div>
  )
}

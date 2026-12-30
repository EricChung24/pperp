import { useEffect, useId, useRef, useState, type KeyboardEvent as ReactKeyboardEvent, type ReactNode } from 'react'

// 手機原生 App 風格的小元件：導覽列、大標題、分組清單、開關、分段控制、
// 底部面板、提示、骨架載入、空白／錯誤畫面、圖示

// ---------------------------------------------------------------------------
// 圖示：線條風格，跟 SF Symbols 的感覺接近
// ---------------------------------------------------------------------------
const PATHS = {
  back: 'M15 5l-7 7 7 7',
  next: 'M9 5l7 7-7 7',
  check: 'M5 12.5l4.5 4.5L19 7.5',
  tray: 'M4 13h4l1.5 3h5L16 13h4M4 13l2.5-7h11L20 13v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1z',
  alert: 'M12 8v5M12 16.5v.5M10.3 4.2 2.6 18a2 2 0 0 0 1.7 3h15.4a2 2 0 0 0 1.7-3L13.7 4.2a2 2 0 0 0-3.4 0z',
  info: 'M12 11v5M12 7.5v.5M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0z',
  search: 'M10.5 17a6.5 6.5 0 1 0 0-13 6.5 6.5 0 0 0 0 13zM20 20l-4.8-4.8',
  close: 'M6 6l12 12M18 6 6 18',
  eye: 'M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12zM12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z',
  eyeOff: 'M3 3l18 18M10.6 6.1A9.6 9.6 0 0 1 12 6c6 0 9.5 6 9.5 6a17 17 0 0 1-3 3.6M6.6 7.2C4 9 2.5 12 2.5 12s3.5 6.5 9.5 6.5c1.6 0 3-.4 4.3-1M9.9 9.9a3 3 0 0 0 4.2 4.2',
  refresh: 'M20 11a8 8 0 1 0-2.3 5.7M20 4v7h-7',
  clock: 'M12 7v5l3 2M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0z',
  logout: 'M15 4h3a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-3M10 16l-4-4 4-4M6 12h10',
  offline: 'M2 8.8a15 15 0 0 1 4.2-2.6M10.7 5a15 15 0 0 1 11.3 3.8M5 12.9a10 10 0 0 1 4-2.2M19 12.9a10 10 0 0 0-2.2-1.6M8.5 16.4a5 5 0 0 1 7 0M12 20h.01M3 3l18 18',
} as const

export type IconName = keyof typeof PATHS

export function Icon(props: { name: IconName; className?: string }) {
  return (
    <svg className={`icon ${props.className ?? ''}`} viewBox="0 0 24 24" aria-hidden="true">
      <path d={PATHS[props.name]} />
    </svg>
  )
}

/** 名字第一個字的圓形頭像 */
export function Avatar(props: { name: string; size?: 'sm' | 'lg' }) {
  return (
    <span className={`avatar ${props.size ?? 'sm'}`} aria-hidden="true">
      {Array.from(props.name.trim())[0] ?? '?'}
    </span>
  )
}

// ---------------------------------------------------------------------------
// 導覽列和大標題：大標題捲出畫面後，導覽列中間才出現小標題（iOS 的做法）
// ---------------------------------------------------------------------------

/** 頁面往下捲超過 threshold 像素時回傳 true */
export function useScrolled(threshold = 36) {
  const [scrolled, setScrolled] = useState(false)
  useEffect(() => {
    const on = () => setScrolled(scrollY > threshold)
    on()
    addEventListener('scroll', on, { passive: true })
    return () => removeEventListener('scroll', on)
  }, [threshold])
  return scrolled
}

export function NavBar(props: {
  title: string
  showTitle?: boolean
  back?: { label: string; onClick: () => void }
  action?: ReactNode
  /** 第一層的頁面左邊放品牌字，往下捲時淡出 */
  brand?: boolean
}) {
  return (
    <header className={`nav ${props.showTitle ? 'solid' : ''}`}>
      <div className="nav-in">
        <div className="nav-side">
          {props.back ? (
            <button type="button" className="nav-btn back" aria-label={`返回${props.back.label}`} onClick={props.back.onClick}>
              <Icon name="back" />
              <span className="back-l" aria-hidden="true">{props.back.label}</span>
            </button>
          ) : (
            props.brand && (
              <span className="brand-mark" aria-hidden="true">
                <span className="mark"><Icon name="check" /></span>
                PPERP
              </span>
            )
          )}
        </div>
        <p className="nav-title" aria-hidden={!props.showTitle}>{props.title}</p>
        <div className="nav-side nav-right">{props.action}</div>
      </div>
    </header>
  )
}

export function LargeTitle(props: {
  title: string
  sub?: ReactNode
  onHelp?: () => void
  children?: ReactNode
  /** 2：放在電腦版右欄的明細標題（20px），頁面最上面的大標題才用 1 */
  level?: 1 | 2
}) {
  const H = props.level === 2 ? 'h2' : 'h1'
  return (
    <div className={`intro ${props.level === 2 ? 'small' : ''}`}>
      <div className="intro-h">
        <H>{props.title}</H>
        {props.onHelp && <button type="button" className="link big" onClick={props.onHelp}>說明</button>}
      </div>
      {props.sub && <p className="intro-s">{props.sub}</p>}
      {props.children}
    </div>
  )
}

// ---------------------------------------------------------------------------
// 分組清單
// ---------------------------------------------------------------------------
export function Group(props: { header?: ReactNode; aside?: ReactNode; footer?: ReactNode; children: ReactNode }) {
  return (
    <section className="group">
      <div className="group-body">
        {(props.header || props.aside) && (
          <div className="group-h">
            <h2>{props.header}</h2>
            {props.aside && <span>{props.aside}</span>}
          </div>
        )}
        {props.children}
      </div>
      {props.footer && <p className="group-f">{props.footer}</p>}
    </section>
  )
}

/** 清單裡一行：左邊標籤、右邊值 */
export function Row(props: { label: ReactNode; value?: ReactNode; strong?: boolean }) {
  return (
    <div className="row">
      <span className="row-l">{props.label}</span>
      {props.value !== undefined && (
        <span className={`row-v ${props.strong ? 'strong' : ''}`}>{props.value ?? '—'}</span>
      )}
    </div>
  )
}

/** iOS 開關 */
export function Toggle(props: { label: string; checked: boolean; onChange: (v: boolean) => void; disabled?: boolean }) {
  return (
    <label className="row toggle-row">
      <span className="row-l">{props.label}</span>
      <button
        type="button"
        role="switch"
        aria-checked={props.checked}
        aria-label={props.label}
        disabled={props.disabled}
        className="switch"
        onClick={() => props.onChange(!props.checked)}
      >
        <span className="knob" />
      </button>
    </label>
  )
}

/** iOS 分段控制：選中的那一格有白色滑塊 */
export function Segmented<T extends string>(props: {
  label: string
  options: { value: T; label: string }[]
  value: T | null
  onChange: (v: T) => void
}) {
  const i = props.options.findIndex((o) => o.value === props.value)
  // 鍵盤：左右方向鍵換選項（跟系統的單選一樣），Tab 只停在選中的那一格
  function onKey(e: ReactKeyboardEvent<HTMLDivElement>) {
    const step = e.key === 'ArrowRight' || e.key === 'ArrowDown' ? 1 : e.key === 'ArrowLeft' || e.key === 'ArrowUp' ? -1 : 0
    if (!step) return
    e.preventDefault()
    const n = props.options.length
    const next = (Math.max(i, 0) + (i < 0 && step > 0 ? 0 : step) + n) % n
    props.onChange(props.options[next].value)
    const buttons = e.currentTarget.querySelectorAll<HTMLButtonElement>('button')
    buttons[next]?.focus()
  }
  return (
    <div
      className="seg"
      role="radiogroup"
      aria-label={props.label}
      onKeyDown={onKey}
      style={{ ['--n' as string]: props.options.length, ['--i' as string]: Math.max(i, 0) }}
    >
      {i >= 0 && <span className="seg-thumb" aria-hidden="true" />}
      {props.options.map((o, k) => (
        <button
          key={o.value}
          type="button"
          role="radio"
          aria-checked={props.value === o.value}
          tabIndex={k === Math.max(i, 0) ? 0 : -1}
          className={props.value === o.value ? 'on' : ''}
          onClick={() => props.onChange(o.value)}
        >
          {o.label}
        </button>
      ))}
    </div>
  )
}

// ---------------------------------------------------------------------------
// 從下方滑出的面板：打開往上滑，關掉往下滑再消失
// ---------------------------------------------------------------------------
export function Sheet(props: { open: boolean; title: string; onClose: () => void; children: ReactNode }) {
  const { shown, closing, panel } = useSheetMotion(props.open, props.onClose)
  const id = useId()
  if (!shown) return null
  return (
    <div className={`sheet-wrap ${closing ? 'closing' : ''}`} onClick={props.onClose}>
      <div
        ref={panel}
        tabIndex={-1}
        className="sheet"
        role="dialog"
        aria-modal="true"
        aria-labelledby={id}
        onClick={(e) => e.stopPropagation()}
      >
        <div className="grab" aria-hidden="true" />
        <div className="sheet-head">
          <span />
          <h2 id={id} className="sheet-t">{props.title}</h2>
          <button type="button" className="link strong" onClick={props.onClose}>完成</button>
        </div>
        {props.children}
      </div>
    </div>
  )
}

/**
 * 確認動作的選單：上面一塊放標題和說明，下面接動作按鈕；另一塊是「取消」。
 * 送出、登出這種做了就不能回頭的動作，一律先用這個問一次。
 */
export function ActionSheet(props: {
  open: boolean
  title: string
  message?: ReactNode
  action: { label: string; onClick: () => void; tone?: 'pri' | 'bad'; busy?: boolean; busyLabel?: string }
  onClose: () => void
}) {
  const { shown, closing, panel } = useSheetMotion(props.open, props.onClose)
  const id = useId()
  if (!shown) return null
  const a = props.action
  return (
    <div className={`sheet-wrap ${closing ? 'closing' : ''}`} onClick={props.onClose}>
      <div
        ref={panel}
        tabIndex={-1}
        className="asheet"
        role="dialog"
        aria-modal="true"
        aria-labelledby={id}
        onClick={(e) => e.stopPropagation()}
      >
        <div className="asheet-card">
          <div className="asheet-head">
            <p id={id} className="asheet-t">{props.title}</p>
            {props.message && <div className="asheet-m">{props.message}</div>}
          </div>
          <button
            type="button"
            className={`asheet-btn ${a.tone ?? 'pri'}`}
            disabled={a.busy}
            data-autofocus
            onClick={a.onClick}
          >
            {a.busy ? a.busyLabel ?? '處理中…' : a.label}
          </button>
        </div>
        <button type="button" className="asheet-card asheet-btn cancel" onClick={props.onClose}>取消</button>
      </div>
    </div>
  )
}

/** 面板的開關動畫：打開往上滑；關掉先往下滑 0.2 秒再拿掉。打開時焦點移到主要按鈕，Esc 關閉。 */
function useSheetMotion(open: boolean, onClose: () => void) {
  const [shown, setShown] = useState(open)
  const [closing, setClosing] = useState(false)
  const panel = useRef<HTMLDivElement>(null)

  useEffect(() => {
    if (open) {
      setShown(true)
      setClosing(false)
      return
    }
    if (!shown) return
    setClosing(true)
    const t = setTimeout(() => {
      setShown(false)
      setClosing(false)
    }, 200)
    return () => clearTimeout(t)
  }, [open, shown])

  // 打開時記住是哪顆按鈕打開的，關掉後焦點回到那裡（用鍵盤或旁白的人才不會迷路）
  useEffect(() => {
    if (!open) return
    const opener = document.activeElement as HTMLElement | null
    return () => {
      if (opener && document.contains(opener)) opener.focus({ preventScroll: true })
    }
  }, [open])

  useEffect(() => {
    if (!open) return
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onClose()
      // Tab 只在面板裡面轉，不會跑到後面的頁面
      if (e.key === 'Tab' && panel.current) {
        const items = [...panel.current.querySelectorAll<HTMLElement>('button:not(:disabled), input, textarea, select, a[href]')]
        if (items.length === 0) return
        const first = items[0]
        const last = items[items.length - 1]
        if (e.shiftKey && document.activeElement === first) {
          e.preventDefault()
          last.focus()
        } else if (!e.shiftKey && document.activeElement === last) {
          e.preventDefault()
          first.focus()
        }
      }
    }
    addEventListener('keydown', onKey)
    const first = panel.current?.querySelector<HTMLElement>('[data-autofocus], input, textarea, select')
    ;(first ?? panel.current)?.focus()
    return () => removeEventListener('keydown', onKey)
  }, [open, onClose, shown])

  return { shown, closing, panel }
}

// ---------------------------------------------------------------------------
// 提示、載入、空白、錯誤
// ---------------------------------------------------------------------------
export function Banner(props: {
  tone: 'bad' | 'warn' | 'ok' | 'info'
  title?: string
  children: ReactNode
  action?: { label: string; onClick: () => void }
}) {
  const icon: IconName = props.tone === 'ok' ? 'check' : props.tone === 'info' ? 'info' : 'alert'
  return (
    <div className={`banner ${props.tone}`} role={props.tone === 'bad' ? 'alert' : 'status'}>
      <Icon name={icon} />
      <div className="banner-b">
        {props.title && <b>{props.title}</b>}
        <span>{props.children}</span>
        {props.action && (
          <button type="button" className="banner-a" onClick={props.action.onClick}>{props.action.label}</button>
        )}
      </div>
    </div>
  )
}

/** 空狀態：置中的灰色圖示加一句話，說明為什麼是空的、接下來會出現什麼 */
export function EmptyState(props: { icon?: IconName; text: string; action?: { label: string; onClick: () => void } }) {
  return (
    <div className="empty" role="status">
      <Icon name={props.icon ?? 'tray'} />
      <p>{props.text}</p>
      {props.action && (
        <button type="button" className="btn plain small" onClick={props.action.onClick}>{props.action.label}</button>
      )}
    </div>
  )
}

/** 讀取失敗：左邊紅線的卡片，說清楚資料不受影響，附重試 */
export function ErrorCard(props: { title: string; message: string; onRetry: () => void }) {
  return (
    <div className="errcard" role="alert">
      <p className="errcard-t">{props.title}</p>
      <p className="errcard-m">{props.message.replace(/[。.]$/, '')}。資料不受影響。</p>
      <button type="button" className="btn plain small" onClick={props.onRetry}>重試</button>
    </div>
  )
}

/** 骨架：資料還沒回來時，先畫出清單的樣子，加流光 */
export function Skeleton(props: { rows?: number; label?: string }) {
  return (
    <div className="group-body skel" role="status" aria-label={props.label ?? '載入中'}>
      {Array.from({ length: props.rows ?? 3 }, (_, i) => (
        <div key={i} className="skel-row">
          <span style={{ width: '58%' }} />
          <span style={{ width: '36%' }} />
        </div>
      ))}
    </div>
  )
}

/** 狀態標籤 */
export function Badge(props: { tone?: 'ok' | 'warn' | 'bad' | 'plain'; children: ReactNode }) {
  return <span className={`badge ${props.tone ?? 'plain'}`}>{props.children}</span>
}

/** 有沒有連上網路：離線時頁面最上面要提示 */
export function useOnline() {
  const [online, setOnline] = useState(() => (typeof navigator === 'undefined' ? true : navigator.onLine !== false))
  useEffect(() => {
    const on = () => setOnline(true)
    const off = () => setOnline(false)
    addEventListener('online', on)
    addEventListener('offline', off)
    return () => {
      removeEventListener('online', on)
      removeEventListener('offline', off)
    }
  }, [])
  return online
}

/** 離線橫條：橘底橘字，放在頁面最上面 */
export function OfflineBar(props: { children: ReactNode }) {
  return (
    <p className="offline" role="status">
      <Icon name="offline" />
      <span>{props.children}</span>
    </p>
  )
}

/** 螢幕夠寬（電腦版 960px 以上）時回傳 true */
export function useWide(query = '(min-width: 960px)') {
  const get = () => typeof matchMedia === 'function' && matchMedia(query).matches
  const [wide, setWide] = useState(get)
  useEffect(() => {
    if (typeof matchMedia !== 'function') return
    const m = matchMedia(query)
    const on = () => setWide(m.matches)
    m.addEventListener?.('change', on)
    return () => m.removeEventListener?.('change', on)
  }, [query])
  return wide
}

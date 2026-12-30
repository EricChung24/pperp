import { useCallback, useEffect, useMemo, useState, type ReactNode } from 'react'
import {
  ApiError,
  type Api,
  type Approver,
  type InspectionDetail,
  type JudgeBody,
  type JudgeResult,
  type PendingInspection,
  type RejectAction,
  type Result,
  type User,
} from '../api/types'
import {
  ActionSheet, Badge, Banner, ErrorCard, Group, Icon, LargeTitle, NavBar, OfflineBar, Row, Segmented, Sheet, Skeleton,
  Toggle, useOnline, useScrolled,
} from '../components/ui'
import { forgetPending } from './Pending'
import { qty, resultName, when } from '../format'
import { canJudge } from '../session'

const RESULTS: { value: Result; label: string }[] = [
  { value: 'pass', label: '合格' },
  { value: 'fail', label: '不合格' },
  { value: 'partial', label: '部分合格' },
  { value: 'bake', label: '要烘烤' },
]

/** 選了結果之後，下面一行說明會發生什麼事 */
const EXPLAIN: Record<Result, string> = {
  pass: '整批可以上架。每一項都要打開才能選。',
  fail: '整批搬到隔離區，要另一位主管簽核。',
  partial: '合格的可以上架，不合格的拆成新批號放隔離區，要主管簽核。',
  bake: '送去烘烤，烘完再重新檢驗。',
}

/** 常用原因，點一下就加進去 */
const QUICK: Record<Exclude<Result, 'pass'>, string[]> = {
  fail: ['標籤與原廠不符', '真空袋破損', '外箱壓傷', '數量不符'],
  partial: ['其中幾盤真空袋破損', '部分外觀刮傷', '部分標籤錯誤'],
  bake: ['濕度卡變色', '真空袋漏氣'],
}

/** 判定原因最多幾個字 */
const REASON_MAX = 500

/** 數量欄位：全形數字轉半形、拿掉千分位逗號和空白，例如「２,０００」→ 2000 */
export function parseQty(text: string): number {
  const half = text.replace(/[０-９]/g, (c) => String.fromCharCode(c.charCodeAt(0) - 0xfee0))
  const clean = half.replace(/[,，\s]/g, '')
  return /^\d+$/.test(clean) ? Number(clean) : NaN
}

/**
 * 手機鍵盤跳出來時：底部的送出列先收起來（不然會擋住正在打字的欄位），
 * 等鍵盤把畫面變矮之後，把正在打字的欄位捲到看得到的地方。
 */
function useTyping() {
  const [typing, setTyping] = useState(false)
  useEffect(() => {
    const isField = (t: EventTarget | null) =>
      t instanceof HTMLElement && t.matches('main input, main textarea, main select')
    const touch = typeof matchMedia === 'function' && matchMedia('(pointer: coarse)').matches
    const onIn = (e: FocusEvent) => {
      if (!isField(e.target)) return
      if (touch) setTyping(true)
    }
    const onOut = (e: FocusEvent) => {
      if (isField(e.target) && !isField(e.relatedTarget)) setTyping(false)
    }
    const vv = typeof visualViewport === 'undefined' ? null : visualViewport
    const onResize = () => {
      const el = document.activeElement
      if (isField(el)) (el as HTMLElement).scrollIntoView({ block: 'center', behavior: 'smooth' })
    }
    addEventListener('focusin', onIn)
    addEventListener('focusout', onOut)
    vv?.addEventListener('resize', onResize)
    return () => {
      removeEventListener('focusin', onIn)
      removeEventListener('focusout', onOut)
      vv?.removeEventListener('resize', onResize)
    }
  }, [])
  return typing
}

const ACTIONS: { value: RejectAction; label: string }[] = [
  { value: 'quarantine', label: '先隔離' },
  { value: 'return_to_supplier', label: '退回供應商' },
]

/** 判定畫面：看貨的資料 → 逐項打開檢查 → 選結果 → 確認送出 */
export function Judge(props: {
  api: Api
  user: User
  id: number
  onBack: () => void
  onOpen: (id: number) => void
  onSwitchUser: () => void
  /** 電腦版放在待檢清單右邊：不放導覽列，標題改小，送出列跟著右欄 */
  embedded?: boolean
  /** 判定成功後通知外面（電腦版用來重新讀左邊的清單） */
  onJudged?: (id: number) => void
}) {
  const { api, id } = props
  const [detail, setDetail] = useState<InspectionDetail | null>(null)
  const [approvers, setApprovers] = useState<Approver[]>([])
  const [loadError, setLoadError] = useState<string | null>(null)
  const [attempt, setAttempt] = useState(0)

  const [checks, setChecks] = useState<Record<string, boolean>>({})
  const [result, setResult] = useState<Result | null>(null)
  const [reason, setReason] = useState('')
  const [passQty, setPassQty] = useState('')
  const [action, setAction] = useState<RejectAction>('quarantine')
  const [approverId, setApproverId] = useState<number | null>(null)

  const [confirming, setConfirming] = useState(false)
  const [help, setHelp] = useState(false)
  const [sending, setSending] = useState(false)
  const [error, setError] = useState<ApiError | null>(null)
  const [done, setDone] = useState<JudgeResult | null>(null)

  const judgeable = canJudge(props.user)
  const scrolled = useScrolled()
  const online = useOnline()
  const typing = useTyping()

  useEffect(() => {
    let alive = true
    setLoadError(null)
    ;(async () => {
      try {
        const d = await api.inspection(id)
        if (!alive) return
        setDetail(d)
        setChecks(Object.fromEntries(d.checklist.map((c) => [c.code, false])))
        if (judgeable && d.status === 'pending') {
          const list = await api.approvers()
          if (!alive) return
          setApprovers(list)
          setApproverId(list[0]?.id ?? null)
        }
      } catch (e) {
        if (alive) setLoadError(e instanceof ApiError ? e.message : '讀取失敗，請再試一次')
      }
    })()
    return () => {
      alive = false
    }
  }, [api, id, judgeable, attempt])

  const needsApproval = result === 'fail' || result === 'partial'
  const total = detail?.qtyBase ?? 0
  const passNumber = parseQty(passQty)
  const checkedCount = Object.values(checks).filter(Boolean).length
  const checkTotal = Object.keys(checks).length
  const qtyOk = Number.isInteger(passNumber) && passNumber > 0 && passNumber < total

  // 送出前先在畫面上檢查一次，規則跟後端一樣；後端還是會再擋一次
  const problems = useMemo(() => {
    const list: string[] = []
    if (!result) list.push('請選擇判定結果')
    if (result === 'pass' && checkedCount < checkTotal)
      list.push('還有項目沒打勾，不能判合格；沒通過的請改判不合格或部分合格')
    if (result && result !== 'pass' && !reason.trim()) list.push('請寫判定原因')
    if (result === 'partial' && !qtyOk) list.push(`合格數量要大於 0、小於 ${qty(total)}`)
    if (!online) list.push('目前離線，連上網路才能送出')
    if (needsApproval && approvers.length === 0) list.push('沒有其他主管可以簽核，請找另一位主管來判定')
    else if (needsApproval && approverId == null) list.push('請選擇簽核的主管')
    return list
  }, [result, checkedCount, checkTotal, reason, qtyOk, total, needsApproval, approvers.length, approverId, online])

  const body = (): JudgeBody => ({
    result: result!,
    checklist: checks,
    reason: result === 'pass' ? undefined : reason.trim(),
    passQtyBase: result === 'partial' ? passNumber : undefined,
    rejectAction: needsApproval ? action : undefined,
    approverId: needsApproval ? approverId ?? undefined : undefined,
  })

  async function send() {
    setSending(true)
    setError(null)
    try {
      setDone(await api.judge(id, body()))
      forgetPending(id)
      props.onJudged?.(id)
    } catch (e) {
      setError(e instanceof ApiError ? e : new ApiError(0, 'UNKNOWN', '送出失敗，請再試一次'))
    } finally {
      setSending(false)
      setConfirming(false)
      if (!props.embedded) scrollTo({ top: 0, behavior: 'smooth' })
    }
  }

  function addReason(text: string) {
    setReason((r) => (r.includes(text) ? r : (r.trim() ? `${r.trim()}、${text}` : text).slice(0, REASON_MAX)))
  }

  const closeSheet = useCallback(() => setConfirming(false), [])
  const closeHelp = useCallback(() => setHelp(false), [])
  const back = { label: '待檢清單', onClick: props.onBack }

  if (loadError)
    return (
      <>
        <Frame embedded={props.embedded} nav={<NavBar title="檢驗" back={back} />}>
          <ErrorCard title="讀不到這批貨" message={loadError} onRetry={() => setAttempt((n) => n + 1)} />
        </Frame>
      </>
    )
  if (!detail)
    return (
      <>
        <Frame embedded={props.embedded} nav={<NavBar title="檢驗" back={back} />}>
          <div className="intro skel-title" aria-hidden="true"><span /><span /></div>
          <Skeleton rows={4} label="讀取這批貨" />
          <Skeleton rows={4} label="讀取檢查項目" />
        </Frame>
      </>
    )

  if (done)
    return (
      <Done api={api} detail={detail} done={done} onBack={props.onBack} onOpen={props.onOpen} embedded={props.embedded} />
    )

  const approverName = approvers.find((a) => a.id === approverId)?.name
  const pending = detail.status === 'pending'
  const name = result ? resultName[result] : ''

  return (
    <>
      {!props.embedded && <NavBar title={detail.itemName} showTitle={scrolled} back={back} />}
      {!online && !props.embedded && <OfflineBar>目前離線。連上網路前，判定送不出去；已經填的不會不見。</OfflineBar>}
      <Wrap embedded={props.embedded} className={pending && judgeable ? 'with-bar' : ''}>
        <LargeTitle
          title={detail.itemName}
          level={props.embedded ? 2 : 1}
          sub={`${detail.itemCode} · ${detail.lotCode}`}
          onHelp={() => setHelp(true)}
        />

        {error && <Banner tone="bad" title="判定沒有送出">{error.message}</Banner>}

        <Group header="這批貨">
          <Row label="數量" value={`${qty(detail.qtyBase)} ${detail.uomName}`} strong />
          <Row label="供應商" value={detail.supplierName} />
          <Row label="原廠批號" value={detail.supplierLotNo} />
          <Row label="Date Code" value={detail.trackDateLabel} />
          <Row label="收貨單" value={detail.receiptCode} />
          <Row label="收貨" value={`${detail.receivedByName ?? '—'} · ${when(detail.receivedAt)}`} />
        </Group>

        {!pending && (
          <Group header="判定結果">
            <Row label="結果" value={<Badge tone={detail.result === 'pass' ? 'ok' : 'warn'}>{resultName[detail.result ?? ''] ?? detail.result}</Badge>} />
            <Row label="判定人" value={detail.inspectorName} />
            {detail.reason && <Row label="原因" value={detail.reason} />}
          </Group>
        )}

        {pending && !judgeable && (
          <Banner tone="bad" title="判定是品檢或主管的工作" action={{ label: '換個身份登入', onClick: props.onSwitchUser }}>
            你現在的身份只能查看這批貨。
          </Banner>
        )}

        {pending && judgeable && (
          <>
            <Group
              header="逐項檢查"
              aside={<span className={checkedCount === checkTotal ? 'all-ok' : ''}>已確認 {checkedCount}/{checkTotal}</span>}
              footer="每一項都確認過再打開；全部通過才能判合格。"
            >
              {detail.checklist.map((c) => (
                <Toggle
                  key={c.code}
                  label={c.name}
                  checked={!!checks[c.code]}
                  onChange={(v) => setChecks((x) => ({ ...x, [c.code]: v }))}
                />
              ))}
            </Group>

            <Group header="判定結果">
              <div className="pad">
                <Segmented label="判定結果" options={RESULTS} value={result} onChange={setResult} />
                <p className="pad-note">{result ? EXPLAIN[result] : '選一個結果，下面會出現要填的欄位。'}</p>
              </div>
            </Group>

            {result === 'partial' && (
              <Group header="合格數量">
                <div className="pad">
                  <span className="input-wrap">
                    <input
                      id="passQty"
                      className="input"
                      aria-label="合格數量"
                      aria-invalid={passQty.trim() !== '' && !qtyOk}
                      type="text"
                      inputMode="numeric"
                      enterKeyHint="done"
                      autoComplete="off"
                      aria-describedby="passQtyNote"
                      placeholder={`1 到 ${qty(total - 1)}`}
                      value={passQty}
                      onChange={(e) => setPassQty(e.target.value)}
                    />
                    <span className="input-unit">{detail.uomName}</span>
                  </span>
                  <p id="passQtyNote" className={`pad-note ${passQty.trim() !== '' && !qtyOk ? 'bad' : ''}`}>
                    {qtyOk
                      ? `不合格 ${qty(total - passNumber)} ${detail.uomName}會拆成新批號，放到隔離區。`
                      : passQty.trim() !== ''
                        ? `請輸入 1 到 ${qty(total - 1)} 之間的數字，這批共 ${qty(total)} ${detail.uomName}。`
                        : `這批共 ${qty(total)} ${detail.uomName}。`}
                  </p>
                </div>
              </Group>
            )}

            {result && result !== 'pass' && (
              <Group header="判定原因">
                <div className="pad">
                  <textarea
                    id="reason"
                    className="input area"
                    aria-label="判定原因"
                    rows={3}
                    maxLength={REASON_MAX}
                    placeholder="寫下看到的狀況"
                    value={reason}
                    onChange={(e) => setReason(e.target.value)}
                  />
                  {reason.length > REASON_MAX - 100 && (
                    <p className="pad-note count" aria-live="polite">{reason.length}/{REASON_MAX} 字</p>
                  )}
                  <div className="chips" role="group" aria-label="常用原因">
                    {QUICK[result].map((q) => (
                      <button key={q} type="button" className="chip" onClick={() => addReason(q)}>{q}</button>
                    ))}
                  </div>
                </div>
              </Group>
            )}

            {needsApproval && (
              <Group header="不合格的處理與簽核" footer="不合格、部分合格要另一位主管簽核，不能自己簽自己。">
                <div className="pad stack">
                  <Segmented label="不合格的處理" options={ACTIONS} value={action} onChange={setAction} />
                  <label className="input-field">
                    <span className="input-l">簽核主管</span>
                    <select
                      id="approver"
                      className="input select"
                      value={approverId ?? ''}
                      onChange={(e) => setApproverId(e.target.value ? Number(e.target.value) : null)}
                    >
                      {approvers.length === 0 && <option value="">沒有其他主管</option>}
                      {approvers.map((a) => (
                        <option key={a.id} value={a.id}>{a.name}</option>
                      ))}
                    </select>
                  </label>
                </div>
              </Group>
            )}

            {problems.length > 1 && (
              <ul className="hints" aria-label="還不能送出的原因">
                {problems.slice(1).map((p) => <li key={p}>{p}</li>)}
              </ul>
            )}
          </>
        )}
      </Wrap>

      {pending && judgeable && (
        <div className={`bar ${props.embedded ? 'inline' : ''} ${typing && !props.embedded ? 'away' : ''}`}>
          <div className="bar-in">
            {problems.length > 0 && <p id="barHint" className="bar-hint" aria-live="polite">{problems[0]}</p>}
            <button
              type="button"
              className="btn"
              disabled={problems.length > 0}
              aria-describedby={problems.length > 0 ? 'barHint' : undefined}
              onClick={() => setConfirming(true)}
            >
              {result ? `判定為${name}` : '判定'}
            </button>
          </div>
        </div>
      )}

      <ActionSheet
        open={confirming}
        title={`判定為「${name}」？送出後就不能改了。`}
        message={
          <>
            <p>{detail.itemName} · {detail.lotCode}</p>
            {result === 'partial' && (
              <p>合格 {qty(passNumber)} {detail.uomName}、不合格 {qty(total - passNumber)} {detail.uomName}</p>
            )}
            {result && result !== 'pass' && <p>原因：{reason.trim()}</p>}
            {needsApproval && <p>{ACTIONS.find((a) => a.value === action)?.label}，由{approverName}簽核</p>}
          </>
        }
        action={{ label: `判定為${name}`, onClick: send, busy: sending, busyLabel: '送出中…' }}
        onClose={closeSheet}
      />

      <Sheet open={help} title="判定的規則" onClose={closeHelp}>
        <div className="card prose">
          <p><b>合格</b>：每一項檢查都要打開。整批可以上架。</p>
          <p><b>不合格</b>：整批搬到隔離區，可以順便開退回供應商的退貨單草稿。要另一位主管簽核。</p>
          <p><b>部分合格</b>：寫合格的數量，不合格的拆成新批號放隔離區。要另一位主管簽核。</p>
          <p><b>要烘烤</b>：濕敏件的濕度卡變色時選這個，烘完會回到待檢清單重驗。</p>
          <p>收這批貨的人不能自己驗，簽核的人也不能是判定的人。</p>
        </div>
      </Sheet>
    </>
  )
}

/** 送出成功的畫面：說清楚這批貨現在在哪、下一步是什麼；還有待檢的話可以直接判下一批 */
function Done(props: {
  embedded?: boolean
  api: Api
  detail: InspectionDetail
  done: JudgeResult
  onBack: () => void
  onOpen: (id: number) => void
}) {
  const { done, detail, api } = props
  const [next, setNext] = useState<PendingInspection | null>(null)

  useEffect(() => {
    let alive = true
    api.pending().then(
      (list) => alive && setNext(list.find((r) => r.inspectionId !== done.inspectionId) ?? null),
      () => {},
    )
    return () => {
      alive = false
    }
  }, [api, done.inspectionId])

  const u = detail.uomName
  const lines: string[] = []
  if (done.result === 'pass') lines.push(`${qty(done.qtyPassedBase)} ${u}都可以上架了，請倉管放到儲位。`)
  if (done.result === 'bake') lines.push('請送去烘烤，烘完會回到待檢清單，再請另一位品檢重驗。')
  if (done.result === 'fail') lines.push(`整批 ${qty(done.qtyFailedBase)} ${u}已搬到隔離區。`)
  if (done.result === 'partial') {
    lines.push(`合格 ${qty(done.qtyPassedBase)} ${u}可以上架。`)
    lines.push(`不合格 ${qty(done.qtyFailedBase)} ${u}拆成 ${done.rejectedLotCode}，已搬到隔離區。`)
  }
  if (done.returnCode) lines.push(`退貨單 ${done.returnCode} 已開好草稿，等倉管寄回供應商。`)
  else if (done.result === 'fail' || done.result === 'partial') lines.push('之後由主管決定退回供應商、報廢或放行。')

  const tone = done.result === 'pass' ? 'ok' : done.result === 'bake' ? 'warn' : 'bad'
  return (
    <>
      <Frame embedded={props.embedded} nav={<NavBar title="檢驗" back={{ label: '待檢清單', onClick: props.onBack }} />}>
        <div className={`done ${tone}`}>
          <span className="done-mark"><Icon name="check" /></span>
          {props.embedded ? <h2>已判定為{resultName[done.result]}</h2> : <h1>已判定為{resultName[done.result]}</h1>}
          <p className="intro-s">{detail.itemName} · {done.lotCode}</p>
        </div>
        <Group header="接下來">
          {lines.map((l) => <div key={l} className="row"><span className="row-l">{l}</span></div>)}
        </Group>
        {/* 同一顆「回待檢清單」不會因為下一批讀到了就被換掉，按到一半不會失效 */}
        <div className="stack">
          {next && (
            <button key="next" type="button" className="btn" onClick={() => props.onOpen(next.inspectionId)}>
              判下一批：{next.itemName}
            </button>
          )}
          <button key="back" type="button" className={next ? 'btn plain' : 'btn'} onClick={props.onBack}>
            回待檢清單
          </button>
        </div>
      </Frame>
    </>
  )
}

/** 單獨一頁時：導覽列＋頁面；放在電腦版右欄時：只有內容 */
function Frame(props: { embedded?: boolean; nav: ReactNode; children: ReactNode }) {
  if (props.embedded) return <div className="detail">{props.children}</div>
  return (
    <>
      {props.nav}
      <main className="page">{props.children}</main>
    </>
  )
}

function Wrap(props: { embedded?: boolean; className?: string; children: ReactNode }) {
  return props.embedded
    ? <div className={`detail ${props.className ?? ''}`}>{props.children}</div>
    : <main className={`page ${props.className ?? ''}`}>{props.children}</main>
}

import { act, screen, waitFor, within } from '@testing-library/react'
import { parseQty } from '../pages/Judge'
import { loginAs, renderApp } from './helpers'

async function openLot(user: ReturnType<typeof renderApp>, item = 'LOT-20261220-002 · 速達現貨') {
  await user.click(await screen.findByText(item))
  await screen.findByText('逐項檢查')
}

describe('第二輪打磨', () => {
  it('數量欄位接受全形數字和千分位逗號', () => {
    expect(parseQty('2,000')).toBe(2000)
    expect(parseQty('２０００')).toBe(2000)
    expect(parseQty(' 1 500 ')).toBe(1500)
    expect(parseQty('12.5')).toBeNaN()
    expect(parseQty('')).toBeNaN()
  })

  it('部分合格輸入「2,000」也算數', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await openLot(user)
    await user.click(screen.getByRole('radio', { name: '部分合格' }))
    await user.type(screen.getByLabelText('判定原因'), '兩盤真空袋破損')
    await user.type(screen.getByLabelText('合格數量'), '2,000')
    expect(screen.getByRole('button', { name: '判定為部分合格' })).toBeEnabled()
    expect(screen.getByText('不合格 500 顆會拆成新批號，放到隔離區。')).toBeInTheDocument()
  })

  it('判定結果可以用方向鍵切換', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await openLot(user)
    await user.click(screen.getByRole('radio', { name: '合格' }))
    await user.keyboard('{ArrowRight}')
    expect(screen.getByRole('radio', { name: '不合格' })).toHaveAttribute('aria-checked', 'true')
    expect(screen.getByRole('radio', { name: '不合格' })).toHaveFocus()
    await user.keyboard('{ArrowLeft}{ArrowLeft}')
    expect(screen.getByRole('radio', { name: '要烘烤' })).toHaveAttribute('aria-checked', 'true')
  })

  it('關掉面板後，焦點回到打開它的按鈕', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await screen.findByText('積層陶瓷電容 0.1uF')
    const help = screen.getByRole('button', { name: '說明' })
    await user.click(help)
    const sheet = screen.getByRole('dialog', { name: '待檢清單怎麼用' })
    await user.click(within(sheet).getByRole('button', { name: '完成' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(help).toHaveFocus()
  })

  it('返回鍵唸得出要回到哪裡，返回後清單馬上出現', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await openLot(user)
    await user.click(screen.getByRole('button', { name: '返回待檢清單' }))
    // 清單直接用上一次讀到的資料畫出來，不先閃骨架
    expect(await screen.findByRole('heading', { name: '待檢清單' })).toBeInTheDocument()
    expect(screen.getByText('積層陶瓷電容 0.1uF')).toBeInTheDocument()
    expect(screen.queryByRole('status', { name: '讀取待檢清單' })).not.toBeInTheDocument()
  })

  it('判完回清單，判過的那批不會先閃出來', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await openLot(user)
    await user.click(screen.getByRole('radio', { name: '要烘烤' }))
    await user.click(screen.getByRole('button', { name: '濕度卡變色' }))
    await user.click(screen.getByRole('button', { name: '判定為要先烘烤' }))
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: '判定為要先烘烤' }))
    await user.click(await screen.findByRole('button', { name: '回待檢清單' }))
    expect(await screen.findByRole('heading', { name: '待檢清單' })).toBeInTheDocument()
    expect(screen.getByText('積層陶瓷電容 0.1uF')).toBeInTheDocument()
    expect(screen.queryByText('LOT-20261220-002 · 速達現貨')).not.toBeInTheDocument()
  })

  it('離線時頂端有橘色橫條，判定按鈕不能按', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await openLot(user)
    for (const sw of screen.getAllByRole('switch')) await user.click(sw)
    await user.click(screen.getByRole('radio', { name: '合格' }))
    expect(screen.getByRole('button', { name: '判定為合格' })).toBeEnabled()

    act(() => {
      dispatchEvent(new Event('offline'))
    })
    expect(screen.getByText(/目前離線。連上網路前，判定送不出去/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '判定為合格' })).toBeDisabled()
    expect(screen.getByText('目前離線，連上網路才能送出')).toBeInTheDocument()

    act(() => {
      dispatchEvent(new Event('online'))
    })
    expect(screen.getByRole('button', { name: '判定為合格' })).toBeEnabled()
  })

  it('換頁時分頁標題跟著換', async () => {
    const user = renderApp()
    expect(document.title).toBe('登入 · PPERP 檢驗')
    await loginAs(user, 'qc@example.com')
    await screen.findByText('積層陶瓷電容 0.1uF')
    expect(document.title).toBe('待檢清單 · PPERP 檢驗')
    await openLot(user)
    expect(document.title).toBe('檢驗判定 · PPERP 檢驗')
  })

  it('錯誤訊息本來就有句號時不會重複', async () => {
    const { ErrorCard } = await import('../components/ui')
    const { render } = await import('@testing-library/react')
    render(<ErrorCard title="讀不到" message="伺服器忙線中。" onRetry={() => {}} />)
    expect(screen.getByText('伺服器忙線中。資料不受影響。')).toBeInTheDocument()
  })
})

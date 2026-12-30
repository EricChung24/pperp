import { screen, within } from '@testing-library/react'
import { setScreenWidth } from './setup'
import { loginAs, renderApp } from './helpers'

describe('專業介面：數字看板、左清單右明細', () => {
  it('上面有數字看板，點「等超過 4 小時」只留那幾批，再點一次看全部', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await screen.findByText('積層陶瓷電容 0.1uF')

    const board = screen.getByRole('group', { name: '待檢數字' })
    const all = within(board).getByRole('button', { name: /等你判定/ })
    expect(all).toHaveTextContent('3 批')
    const late = within(board).getByRole('button', { name: /等超過 4 小時/ })
    expect(late).toHaveTextContent('1 批')

    await user.click(late)
    expect(late).toHaveAttribute('aria-pressed', 'true')
    expect(screen.getByText('LOT-20261220-002 · 速達現貨')).toBeInTheDocument()
    expect(screen.queryByText('積層陶瓷電容 0.1uF')).not.toBeInTheDocument()

    await user.click(late)
    expect(screen.getByText('積層陶瓷電容 0.1uF')).toBeInTheDocument()
  })

  it('手機版不分左右欄，點一批會換到判定頁', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await user.click(await screen.findByText('積層陶瓷電容 0.1uF'))
    expect(await screen.findByRole('heading', { level: 1, name: '積層陶瓷電容 0.1uF' })).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: '待檢清單' })).not.toBeInTheDocument()
  })

  it('電腦版：左邊清單、右邊判定，同一頁不換頁', async () => {
    setScreenWidth(1280)
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await screen.findByText('積層陶瓷電容 0.1uF')
    const right = screen.getByRole('region', { name: '判定' })
    expect(within(right).getByText('點左邊一批貨，就在這裡逐項檢查和判定。')).toBeInTheDocument()

    await user.click(screen.getByText('LOT-20261220-002 · 速達現貨'))
    expect(location.hash).toBe('#inspection-2')
    // 清單還在，右邊出現判定畫面；明細標題是 h2，頁面的大標題還是「待檢清單」
    expect(screen.getByRole('heading', { level: 1, name: '待檢清單' })).toBeInTheDocument()
    expect(await within(right).findByRole('heading', { level: 2, name: '32 位元微控制器' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: '返回待檢清單' })).not.toBeInTheDocument()
    const row = screen.getByText('LOT-20261220-002 · 速達現貨').closest('button')!
    expect(row).toHaveAttribute('aria-current', 'true')
  })

  it('電腦版判完後，左邊清單自動拿掉那一批', async () => {
    setScreenWidth(1280)
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await user.click(await screen.findByText('LOT-20261220-003 · 速達現貨'))
    const right = screen.getByRole('region', { name: '判定' })
    await within(right).findByText('逐項檢查')
    await user.click(within(right).getByRole('radio', { name: '要烘烤' }))
    await user.click(within(right).getByRole('button', { name: '濕度卡變色' }))
    await user.click(within(right).getByRole('button', { name: '判定為要先烘烤' }))
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: '判定為要先烘烤' }))

    expect(await within(right).findByRole('heading', { name: '已判定為要先烘烤' })).toBeInTheDocument()
    const left = screen.getByRole('region', { name: '待檢的貨' })
    await within(left).findByText('LOT-20261220-002 · 速達現貨')
    expect(within(left).queryByText('LOT-20261220-003 · 速達現貨')).not.toBeInTheDocument()
  })
})

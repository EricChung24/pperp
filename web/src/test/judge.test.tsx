import { screen, waitFor, within } from '@testing-library/react'
import { loginAs, renderApp } from './helpers'

async function openFirst(email = 'qc@example.com', item = 'LOT-20261220-002 · 速達現貨') {
  const user = renderApp()
  await loginAs(user, email)
  await user.click(await screen.findByText(item))
  await screen.findByText('逐項檢查')
  return user
}

async function checkAll(user: Awaited<ReturnType<typeof openFirst>>) {
  for (const sw of screen.getAllByRole('switch')) await user.click(sw)
}

describe('檢驗判定', () => {
  it('全部打勾才能判合格，確認後顯示結果', async () => {
    const user = await openFirst()
    await user.click(screen.getByRole('radio', { name: '合格' }))

    const send = screen.getByRole('button', { name: '判定為合格' })
    expect(send).toBeDisabled()
    expect(screen.getByText(/還有項目沒打勾，不能判合格/)).toBeInTheDocument()

    await checkAll(user)
    expect(send).toBeEnabled()
    await user.click(send)

    const sheet = screen.getByRole('dialog', { name: '判定為「合格」？送出後就不能改了。' })
    await user.click(within(sheet).getByRole('button', { name: '判定為合格' }))

    expect(await screen.findByRole('heading', { name: '已判定為合格' })).toBeInTheDocument()
    expect(screen.getByText('2,500 顆都可以上架了，請倉管放到儲位。')).toBeInTheDocument()
  })

  it('不合格要寫原因、選主管；退回供應商會開退貨單草稿', async () => {
    const user = await openFirst()
    await user.click(screen.getByRole('radio', { name: '不合格' }))
    expect(screen.getByText('請寫判定原因')).toBeInTheDocument()

    await user.type(screen.getByLabelText('判定原因'), '標籤字體和原廠不同')
    await user.click(screen.getByRole('radio', { name: '退回供應商' }))
    expect(screen.getByLabelText('簽核主管')).toHaveDisplayValue('李主管')

    await user.click(screen.getByRole('button', { name: '判定為不合格' }))
    const sheet = screen.getByRole('dialog', { name: '判定為「不合格」？送出後就不能改了。' })
    expect(within(sheet).getByText('原因：標籤字體和原廠不同')).toBeInTheDocument()
    expect(within(sheet).getByText('退回供應商，由李主管簽核')).toBeInTheDocument()
    await user.click(within(sheet).getByRole('button', { name: '判定為不合格' }))

    expect(await screen.findByRole('heading', { name: '已判定為不合格' })).toBeInTheDocument()
    expect(screen.getByText(/退貨單 RT-20261220-001 已開好草稿/)).toBeInTheDocument()
  })

  it('部分合格的數量要在範圍內，送出後顯示拆出的批號', async () => {
    const user = await openFirst()
    await user.click(screen.getByRole('radio', { name: '部分合格' }))
    await user.type(screen.getByLabelText('判定原因'), '兩盤真空袋破損')
    await user.type(screen.getByLabelText('合格數量'), '2500')
    expect(screen.getByText('合格數量要大於 0、小於 2,500')).toBeInTheDocument()

    await user.clear(screen.getByLabelText('合格數量'))
    await user.type(screen.getByLabelText('合格數量'), '2000')
    await user.click(screen.getByRole('button', { name: '判定為部分合格' }))
    const sheet = screen.getByRole('dialog')
    expect(within(sheet).getByText('合格 2,000 顆、不合格 500 顆')).toBeInTheDocument()
    await user.click(within(sheet).getByRole('button', { name: '判定為部分合格' }))

    expect(await screen.findByText('不合格 500 顆拆成 LOT-20261220-002-1，已搬到隔離區。')).toBeInTheDocument()
  })

  it('後端擋下時把原因顯示出來：主管不能驗自己收的貨', async () => {
    const user = await openFirst('manager@example.com', 'LOT-20261220-004 · 速達現貨')
    await checkAll(user)
    await user.click(screen.getByRole('radio', { name: '合格' }))
    await user.click(screen.getByRole('button', { name: '判定為合格' }))
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: '判定為合格' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('判定沒有送出收這批貨或送烘烤的人不能自己驗')
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(screen.getByRole('button', { name: '判定為合格' })).toBeEnabled()
  })

  it('主管自己判不合格，沒有其他主管可以簽，按鈕不能按', async () => {
    const user = await openFirst('manager@example.com')
    await user.click(screen.getByRole('radio', { name: '不合格' }))
    await user.type(screen.getByLabelText('判定原因'), '外箱壓傷')

    expect(screen.getByText('沒有其他主管可以簽核，請找另一位主管來判定')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '判定為不合格' })).toBeDisabled()
  })

  it('倉管只能看，看不到判定按鈕', async () => {
    const user = renderApp()
    await loginAs(user, 'warehouse@example.com')
    await user.click(await screen.findByText('LOT-20261220-002 · 速達現貨'))

    expect(await screen.findByText('這批貨')).toBeInTheDocument()
    expect(screen.getByRole('alert')).toHaveTextContent('判定是品檢或主管的工作')
    expect(screen.queryByText('逐項檢查')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^判定/ })).not.toBeInTheDocument()

    // 按「換個身份登入」回到登入頁
    await user.click(screen.getByRole('button', { name: '換個身份登入' }))
    expect(await screen.findByRole('button', { name: '登入' })).toBeInTheDocument()
  })

  it('取消確認不會送出', async () => {
    const user = await openFirst()
    await user.click(screen.getByRole('radio', { name: '要烘烤' }))
    await user.type(screen.getByLabelText('判定原因'), '濕度卡變色')
    await user.click(screen.getByRole('button', { name: '判定為要先烘烤' }))
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: '取消' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(screen.getByRole('button', { name: '判定為要先烘烤' })).toBeEnabled()
  })

  it('還沒選結果時，按鈕只寫「判定」而且不能按', async () => {
    await openFirst()
    expect(screen.getByRole('button', { name: '判定' })).toBeDisabled()
  })

  it('檢查項目旁邊顯示已確認幾項', async () => {
    const user = await openFirst()
    expect(screen.getByText('已確認 0/4')).toBeInTheDocument()
    await user.click(screen.getByRole('switch', { name: '標籤' }))
    expect(screen.getByText('已確認 1/4')).toBeInTheDocument()
  })

  it('點常用原因會加進判定原因，不會重複', async () => {
    const user = await openFirst()
    await user.click(screen.getByRole('radio', { name: '不合格' }))
    await user.click(screen.getByRole('button', { name: '真空袋破損' }))
    await user.click(screen.getByRole('button', { name: '外箱壓傷' }))
    await user.click(screen.getByRole('button', { name: '真空袋破損' }))
    expect(screen.getByLabelText('判定原因')).toHaveValue('真空袋破損、外箱壓傷')
  })

  it('判完可以直接判下一批', async () => {
    const user = await openFirst()
    await user.click(screen.getByRole('radio', { name: '要烘烤' }))
    await user.click(screen.getByRole('button', { name: '濕度卡變色' }))
    await user.click(screen.getByRole('button', { name: '判定為要先烘烤' }))
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: '判定為要先烘烤' }))

    await user.click(await screen.findByRole('button', { name: '判下一批：積層陶瓷電容 0.1uF' }))
    expect(location.hash).toBe('#inspection-3')
    expect(await screen.findByRole('heading', { name: '積層陶瓷電容 0.1uF' })).toBeInTheDocument()
  })
})

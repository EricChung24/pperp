import { screen, within } from '@testing-library/react'
import { loginAs, renderApp } from './helpers'

describe('登入', () => {
  it('登入成功後看到待檢清單和自己的名字', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')

    expect(await screen.findByRole('heading', { name: '待檢清單' })).toBeInTheDocument()
    expect(await screen.findByText('3 批等你判定')).toBeInTheDocument()
    expect(location.hash).toBe('#pending')

    // 右上角的名字打開帳號選單，看得到自己的角色和 email
    await user.click(screen.getByRole('button', { name: '帳號' }))
    const sheet = screen.getByRole('dialog', { name: '黃品檢' })
    expect(within(sheet).getByText(/品檢 · qc@example.com/)).toBeInTheDocument()
    expect(within(sheet).getByRole('button', { name: '登出' })).toBeInTheDocument()
  })

  it('密碼錯誤會顯示後端的錯誤訊息', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com', 'wrong')

    expect(await screen.findByRole('alert')).toHaveTextContent('帳號或密碼錯誤')
  })

  it('沒填就按登入，提示要輸入', async () => {
    const user = renderApp()
    await user.click(screen.getByRole('button', { name: '登入' }))
    expect(screen.getByRole('alert')).toHaveTextContent('請輸入 email 和密碼')
  })

  it('點範例帳號會幫忙填好', async () => {
    const user = renderApp()
    await user.click(screen.getByRole('button', { name: /李主管/ }))
    expect(screen.getByLabelText('Email')).toHaveValue('manager@example.com')
    expect(screen.getByLabelText('密碼')).toHaveValue('demo1234')
  })

  it('登出後回到登入頁，重新整理也不會自動登入', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await screen.findByRole('heading', { name: '待檢清單' })
    await user.click(screen.getByRole('button', { name: '帳號' }))
    await user.click(screen.getByRole('button', { name: '登出' }))

    expect(await screen.findByRole('button', { name: '登入' })).toBeInTheDocument()
    expect(localStorage.getItem('pperp.session')).toBeNull()
  })

  it('可以切換顯示密碼', async () => {
    const user = renderApp()
    const pwd = screen.getByLabelText('密碼')
    expect(pwd).toHaveAttribute('type', 'password')
    await user.click(screen.getByRole('button', { name: '顯示密碼' }))
    expect(pwd).toHaveAttribute('type', 'text')
    await user.click(screen.getByRole('button', { name: '隱藏密碼' }))
    expect(pwd).toHaveAttribute('type', 'password')
  })
})

describe('存的登入資料壞掉', () => {
  it('localStorage 裡的資料少了欄位，就回到登入頁，不會當掉', async () => {
    localStorage.setItem('pperp.session', JSON.stringify({ token: 'x', expiresAt: '2999-01-01T00:00:00Z' }))
    renderApp()
    expect(await screen.findByRole('button', { name: '登入' })).toBeInTheDocument()
    expect(localStorage.getItem('pperp.session')).toBeNull()
  })

  it('expiresAt 不是日期也當作過期', async () => {
    localStorage.setItem('pperp.session', JSON.stringify({ token: 'x', expiresAt: 'abc', user: { id: 4, name: '黃品檢', email: 'qc@example.com', roles: ['qc'] } }))
    renderApp()
    expect(await screen.findByRole('button', { name: '登入' })).toBeInTheDocument()
  })
})

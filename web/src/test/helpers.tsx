import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import App from '../App'
import { createMockApi } from '../api/mock'

/** 用假資料 API 開整個 App（不等待、立即回應） */
export function renderApp() {
  const user = userEvent.setup()
  render(<App makeApi={(getToken) => createMockApi(getToken, 0)} />)
  return user
}

/** 從登入頁登入，等到待檢清單出現 */
export async function loginAs(user: ReturnType<typeof userEvent.setup>, email: string, password = 'demo1234') {
  await user.type(screen.getByLabelText('Email'), email)
  await user.type(screen.getByLabelText('密碼'), password)
  await user.click(screen.getByRole('button', { name: '登入' }))
}

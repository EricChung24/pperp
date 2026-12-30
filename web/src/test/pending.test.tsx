import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import App from '../App'
import { createMockApi } from '../api/mock'
import { ApiError } from '../api/types'
import { loginAs, renderApp } from './helpers'

describe('待檢清單', () => {
  it('列出每一批待檢的貨：品名、數量、批號、供應商', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')

    expect(await screen.findByText('積層陶瓷電容 0.1uF')).toBeInTheDocument()
    expect(screen.getByText('4,000 顆')).toBeInTheDocument()
    expect(screen.getByText('LOT-20261220-003 · 速達現貨')).toBeInTheDocument()
    expect(screen.getByText('3 批等你判定')).toBeInTheDocument()
  })

  it('倉管看得到清單，但會提示只能查看', async () => {
    const user = renderApp()
    await loginAs(user, 'warehouse@example.com')

    expect(await screen.findByText('你的角色只能查看，判定要由品檢或主管來做。')).toBeInTheDocument()
  })

  it('點一列就進到那一批的判定畫面', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await user.click(await screen.findByText('積層陶瓷電容 0.1uF'))

    expect(location.hash).toBe('#inspection-3')
    expect(await screen.findByText('逐項檢查')).toBeInTheDocument()
  })

  it('客服沒有檢驗畫面', async () => {
    const user = renderApp()
    await loginAs(user, 'sales@example.com')
    expect(await screen.findByText(/你的角色沒有檢驗相關的畫面/)).toBeInTheDocument()
  })

  it('搜尋可以用品名、批號、供應商過濾，找不到時說清楚', async () => {
    const user = renderApp()
    await loginAs(user, 'qc@example.com')
    await screen.findByText('積層陶瓷電容 0.1uF')

    await user.type(screen.getByPlaceholderText('品名、批號、供應商'), '電容')
    expect(screen.getByText('積層陶瓷電容 0.1uF')).toBeInTheDocument()
    expect(screen.queryByText('LOT-20261220-002 · 速達現貨')).not.toBeInTheDocument()

    await user.clear(screen.getByPlaceholderText('品名、批號、供應商'))
    await user.type(screen.getByPlaceholderText('品名、批號、供應商'), '不存在的東西')
    expect(screen.getByText(/找不到「不存在的東西」/)).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: '清除搜尋' }))
    expect(screen.getByText('LOT-20261220-002 · 速達現貨')).toBeInTheDocument()
  })

  it('讀不到時顯示錯誤畫面，按「重試」就重新讀', async () => {
    let failOnce = true
    const user = userEvent.setup()
    render(
      <App
        makeApi={(getToken) => {
          const api = createMockApi(getToken, 0)
          return {
            ...api,
            pending: () => {
              if (failOnce) {
                failOnce = false
                return Promise.reject(new ApiError(0, 'NETWORK', '連不上伺服器，請確認 API 有在跑'))
              }
              return api.pending()
            },
          }
        }}
      />,
    )
    await loginAs(user, 'qc@example.com')

    expect(await screen.findByText('讀不到待檢清單')).toBeInTheDocument()
    expect(screen.getByRole('alert')).toHaveTextContent('連不上伺服器，請確認 API 有在跑。資料不受影響。')
    await user.click(screen.getByRole('button', { name: '重試' }))
    expect(await screen.findByText('積層陶瓷電容 0.1uF')).toBeInTheDocument()
  })
})

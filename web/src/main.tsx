import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import App, { type MakeApi } from './App'
import { createHttpApi } from './api/http'
import { createMockApi } from './api/mock'
import './styles.css'

// VITE_MOCK=1（npm run build:preview）時用假資料，其餘都連真的 API
const demo = import.meta.env.VITE_MOCK === '1'
const makeApi: MakeApi = demo ? (getToken) => createMockApi(getToken) : (getToken, onOut) => createHttpApi(getToken, onOut)

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App makeApi={makeApi} demo={demo} />
  </StrictMode>,
)

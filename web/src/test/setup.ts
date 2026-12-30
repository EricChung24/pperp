import '@testing-library/jest-dom/vitest'
import { cleanup } from '@testing-library/react'
import { afterEach, beforeEach } from 'vitest'

/** 模擬螢幕寬度：預設是 iPhone 的 390px；電腦版的測試用 setScreenWidth(1280) */
let screenWidth = 390
export function setScreenWidth(w: number) {
  screenWidth = w
}
function fakeMatchMedia(query: string): MediaQueryList {
  const min = /min-width:\s*(\d+)px/.exec(query)
  const matches = min ? screenWidth >= Number(min[1]) : false
  return {
    matches,
    media: query,
    onchange: null,
    addEventListener: () => {},
    removeEventListener: () => {},
    addListener: () => {},
    removeListener: () => {},
    dispatchEvent: () => false,
  } as MediaQueryList
}

// 每個測試都從「手機、沒登入、在首頁」開始
beforeEach(() => {
  screenWidth = 390
  window.matchMedia = fakeMatchMedia
  localStorage.clear()
  history.replaceState(null, '', '/')
  window.scrollTo = () => {}
})
afterEach(() => cleanup())

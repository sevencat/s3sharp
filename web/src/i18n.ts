import { createI18n } from 'vue-i18n'

import enUS from './locales/en-US'
import zhCN from './locales/zh-CN'

export type AppLocale = 'zh-CN' | 'en-US'

function initialLocale(): AppLocale {
  try {
    const stored = localStorage.getItem('s3sharp.locale')
    if (stored === 'zh-CN' || stored === 'en-US') {
      return stored
    }
  } catch {
    // Ignore storage failures.
  }
  return navigator.language.toLowerCase().startsWith('zh') ? 'zh-CN' : 'en-US'
}

export const i18n = createI18n({
  legacy: false,
  locale: initialLocale(),
  fallbackLocale: 'en-US',
  messages: {
    'zh-CN': zhCN,
    'en-US': enUS,
  },
})

import { computed, ref } from 'vue'
import { defineStore } from 'pinia'

import { i18n, type AppLocale } from '@/i18n'

export type AppTheme = 'dark' | 'light'

const THEME_KEY = 's3sharp.theme'
const LOCALE_KEY = 's3sharp.locale'
const SIDEBAR_KEY = 's3sharp.sidebar'

function readStored<T extends string>(key: string, fallback: T, allowed: readonly T[]): T {
  try {
    const value = localStorage.getItem(key)
    return value && (allowed as readonly string[]).includes(value) ? (value as T) : fallback
  } catch {
    return fallback
  }
}

function initialTheme(): AppTheme {
  const applied = document.documentElement.dataset.theme
  if (applied === 'light' || applied === 'dark') {
    return applied
  }
  return 'dark'
}

function initialLocale(): AppLocale {
  try {
    const stored = localStorage.getItem(LOCALE_KEY)
    if (stored === 'zh-CN' || stored === 'en-US') {
      return stored
    }
  } catch {
    // Ignore storage failures.
  }
  return navigator.language.toLowerCase().startsWith('zh') ? 'zh-CN' : 'en-US'
}

export const useUiStore = defineStore('ui', () => {
  const theme = ref<AppTheme>(initialTheme())
  const locale = ref<AppLocale>(initialLocale())
  const sidebarCollapsed = ref(readStored(SIDEBAR_KEY, 'expanded', ['expanded', 'collapsed']) === 'collapsed')
  const mobileNavOpen = ref(false)

  const isDark = computed(() => theme.value === 'dark')

  function applyTheme(): void {
    const root = document.documentElement
    root.dataset.theme = theme.value
    root.classList.toggle('dark', theme.value === 'dark')
    document.body.classList.toggle('body--dark', theme.value === 'dark')
    try {
      localStorage.setItem(THEME_KEY, theme.value)
    } catch {
      // Private browsing can reject storage; the theme still applies for the session.
    }
  }

  function setTheme(next: AppTheme): void {
    theme.value = next
    applyTheme()
  }

  function toggleTheme(): void {
    setTheme(theme.value === 'dark' ? 'light' : 'dark')
  }

  function applyLocale(): void {
    i18n.global.locale.value = locale.value
    document.documentElement.lang = locale.value
    try {
      localStorage.setItem(LOCALE_KEY, locale.value)
    } catch {
      // Ignore storage failures.
    }
  }

  function setLocale(next: AppLocale): void {
    locale.value = next
    applyLocale()
  }

  function toggleLocale(): void {
    setLocale(locale.value === 'zh-CN' ? 'en-US' : 'zh-CN')
  }

  function toggleSidebar(): void {
    sidebarCollapsed.value = !sidebarCollapsed.value
    try {
      localStorage.setItem(SIDEBAR_KEY, sidebarCollapsed.value ? 'collapsed' : 'expanded')
    } catch {
      // Ignore storage failures.
    }
  }

  function setMobileNav(open: boolean): void {
    mobileNavOpen.value = open
  }

  return {
    theme,
    locale,
    sidebarCollapsed,
    mobileNavOpen,
    isDark,
    applyTheme,
    setTheme,
    toggleTheme,
    applyLocale,
    setLocale,
    toggleLocale,
    toggleSidebar,
    setMobileNav,
  }
})

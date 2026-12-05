import { computed, ref } from 'vue'
import { defineStore } from 'pinia'

import { api, ApiError, type SessionInfo } from '@/lib/api'
import { hasRole, type ConsoleRole } from '@/lib/roles'

interface SessionUser {
  name: string
  role: ConsoleRole
  authSource: string
}

export const useSessionStore = defineStore('session', () => {
  const user = ref<SessionUser | null>(null)
  const status = ref<'idle' | 'checking' | 'authenticated' | 'anonymous'>('idle')
  const lastError = ref<string | null>(null)

  const isAuthenticated = computed(() => user.value !== null)
  const isAdmin = computed(() => hasRole(user.value?.role, 'admin'))
  const canAudit = computed(() => hasRole(user.value?.role, 'auditor'))
  const canOperate = computed(() => hasRole(user.value?.role, 'operator'))

  async function bootstrap(): Promise<boolean> {
    status.value = 'checking'
    try {
      const info: SessionInfo = await api.session()
      user.value = { name: info.name, role: info.role, authSource: info.authSource }
      status.value = 'authenticated'
      lastError.value = null
      return true
    } catch (error) {
      user.value = null
      status.value = 'anonymous'
      if (!(error instanceof ApiError) || (error.status !== 401 && error.status !== 403)) {
        lastError.value = error instanceof Error ? error.message : String(error)
      }
      return false
    }
  }

  async function signIn(userName: string, password: string): Promise<void> {
    await api.login(userName, password)
    const ok = await bootstrap()
    if (!ok) {
      throw new ApiError('session_lost', 'Signed in but the session could not be read.', 401)
    }
  }

  async function signOut(): Promise<void> {
    try {
      await api.logout()
    } catch {
      // A failed logout still clears local state; the cookie expires server-side.
    }
    clear()
  }

  function clear(): void {
    user.value = null
    status.value = 'anonymous'
  }

  return {
    user,
    status,
    lastError,
    isAuthenticated,
    isAdmin,
    canAudit,
    canOperate,
    bootstrap,
    signIn,
    signOut,
    clear,
  }
})

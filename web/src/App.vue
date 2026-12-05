<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, watch } from 'vue'
import { useI18n } from 'vue-i18n'

import AccessDenied from '@/components/AccessDenied.vue'
import AppShell from '@/components/AppShell.vue'
import { canOpenRoute } from '@/lib/access'
import { roleKey } from '@/lib/roles'
import { currentRoute, routeKey } from '@/router'
import { useSessionStore } from '@/stores/session'
import { useUiStore } from '@/stores/ui'
import AccessKeysPage from '@/views/AccessKeysPage.vue'
import AuditPage from '@/views/AuditPage.vue'
import BucketDetailPage from '@/views/BucketDetailPage.vue'
import BucketsPage from '@/views/BucketsPage.vue'
import DashboardPage from '@/views/DashboardPage.vue'
import HealthPage from '@/views/HealthPage.vue'
import IamPage from '@/views/IamPage.vue'
import LoginPage from '@/views/LoginPage.vue'
import SettingsPage from '@/views/SettingsPage.vue'

const { t } = useI18n()
const session = useSessionStore()
const ui = useUiStore()

const views = {
  dashboard: DashboardPage,
  buckets: BucketsPage,
  health: HealthPage,
  iam: IamPage,
  'access-keys': AccessKeysPage,
  audit: AuditPage,
  settings: SettingsPage,
}

const booting = computed(() => session.status === 'idle' || session.status === 'checking')

const activeView = computed(() => {
  const key = routeKey(currentRoute.value)
  return views[key as keyof typeof views] ?? DashboardPage
})

const allowed = computed(() => canOpenRoute(currentRoute.value, session))

const roleLabel = computed(() => t(`roles.${roleKey(session.user?.role)}`))

function onUnauthorized(): void {
  session.clear()
}

watch(
  [currentRoute, () => ui.locale],
  () => {
    const route = currentRoute.value
    const label =
      route.name === 'bucket'
        ? `${route.bucket} · ${t('nav.buckets')}`
        : t(`nav.${route.name}`)
    document.title = `${label} · ${t('brand.name')}`
  },
  { immediate: true },
)

onMounted(() => {
  ui.applyTheme()
  ui.applyLocale()
  window.addEventListener('s3sharp:unauthorized', onUnauthorized)
  void session.bootstrap()
})

onBeforeUnmount(() => {
  window.removeEventListener('s3sharp:unauthorized', onUnauthorized)
})
</script>

<template>
  <div v-if="booting" class="boot-screen">
    <div class="boot-screen__mark">S3</div>
    <div class="boot-screen__spinner" />
    <p>{{ t('boot.checking') }}</p>
  </div>

  <LoginPage v-else-if="!session.user" />

  <AppShell v-else>
    <AccessDenied v-if="!allowed" :role="roleLabel" />
    <BucketDetailPage
      v-else-if="currentRoute.name === 'bucket'"
      :bucket="currentRoute.bucket"
    />
    <component :is="activeView" v-else />
  </AppShell>
</template>

<style scoped>
.boot-screen {
  min-height: 100vh;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 16px;
  background: var(--s3-bg);
}

.boot-screen__mark {
  display: grid;
  place-items: center;
  width: 46px;
  height: 46px;
  border-radius: 13px;
  background: linear-gradient(150deg, var(--s3-primary), var(--s3-primary-strong));
  color: #04120f;
  font-size: 15px;
  font-weight: 750;
}

.boot-screen__spinner {
  width: 22px;
  height: 22px;
  border-radius: 999px;
  border: 2px solid var(--s3-border-strong);
  border-top-color: var(--s3-primary);
  animation: boot-spin 0.8s linear infinite;
}

.boot-screen p {
  margin: 0;
  font-size: 13px;
  color: var(--s3-muted);
}

@keyframes boot-spin {
  to {
    transform: rotate(360deg);
  }
}
</style>

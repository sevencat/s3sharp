<script setup lang="ts">
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import { QBtn, QItem, QItemLabel, QItemSection, QList, QMenu, QSeparator } from 'quasar'

import AppIcon from './AppIcon.vue'
import { canOpenRoute } from '@/lib/access'
import { currentRoute, navigate, routeKey, type RouteName } from '@/router'
import { roleKey } from '@/lib/roles'
import { useSessionStore } from '@/stores/session'
import { useUiStore } from '@/stores/ui'

interface NavItem {
  name: RouteName
  icon: string
}

interface NavGroup {
  key: string
  items: NavItem[]
}

const { t } = useI18n()
const session = useSessionStore()
const ui = useUiStore()

const groups: NavGroup[] = [
  {
    key: 'overview',
    items: [
      { name: 'dashboard', icon: 'dashboard' },
      { name: 'health', icon: 'pulse' },
    ],
  },
  {
    key: 'data',
    items: [
      { name: 'buckets', icon: 'bucket' },
      { name: 'access-keys', icon: 'key' },
      { name: 'iam', icon: 'shield' },
    ],
  },
  {
    key: 'operations',
    items: [
      { name: 'audit', icon: 'audit' },
      { name: 'settings', icon: 'settings' },
    ],
  },
]

function visible(item: NavItem): boolean {
  return canOpenRoute(item.name, session)
}

const activeKey = computed(() => routeKey(currentRoute.value))

const crumb = computed(() => {
  const route = currentRoute.value
  if (route.name === 'bucket') {
    return `${t('nav.buckets')} / ${route.bucket}`
  }
  return t(`nav.${route.name}`)
})

const roleLabel = computed(() => t(`roles.${roleKey(session.user?.role)}`))

const initials = computed(() => {
  const name = session.user?.name ?? '?'
  return name.slice(0, 1).toUpperCase()
})

function go(name: RouteName): void {
  navigate({ name })
  ui.setMobileNav(false)
}

async function signOut(): Promise<void> {
  await session.signOut()
}
</script>

<template>
  <div class="shell" :class="{ 'shell--collapsed': ui.sidebarCollapsed }">
    <div
      v-if="ui.mobileNavOpen"
      class="shell__scrim"
      role="presentation"
      @click="ui.setMobileNav(false)"
    />

    <aside class="shell__aside" :class="{ 'is-open': ui.mobileNavOpen }">
      <div class="brand">
        <div class="brand__mark">S3</div>
        <div class="brand__text">
          <strong>{{ t('brand.name') }}</strong>
          <span>{{ t('brand.product') }}</span>
        </div>
        <span class="brand__badge">{{ t('brand.badge') }}</span>
      </div>

      <nav class="nav" :aria-label="t('shell.menu')">
        <div v-for="group in groups" :key="group.key" class="nav-group">
          <div class="nav-group__label">{{ t(`navGroups.${group.key}`) }}</div>
          <button
            v-for="item in group.items.filter(visible)"
            :key="item.name"
            type="button"
            class="nav-item"
            :class="{ 'is-active': activeKey === item.name || (item.name === 'buckets' && activeKey === 'bucket') }"
            :title="ui.sidebarCollapsed ? t(`nav.${item.name}`) : undefined"
            @click="go(item.name)"
          >
            <AppIcon :name="item.icon" :size="18" />
            <span class="nav-item__text">{{ t(`nav.${item.name}`) }}</span>
          </button>
        </div>
      </nav>

      <div class="aside-foot">
        <button
          type="button"
          class="aside-foot__toggle"
          :title="ui.sidebarCollapsed ? t('shell.expand') : t('shell.collapse')"
          @click="ui.toggleSidebar()"
        >
          <AppIcon name="chevronRight" :size="16" class="aside-foot__chevron" />
          <span class="nav-item__text">{{ t('shell.collapse') }}</span>
        </button>
      </div>
    </aside>

    <div class="shell__main">
      <header class="topbar">
        <button
          type="button"
          class="icon-btn mobile-only"
          :aria-label="t('shell.menu')"
          @click="ui.setMobileNav(true)"
        >
          <AppIcon name="menu" :size="19" />
        </button>

        <div class="crumb">
          <span class="crumb__root">{{ t('shell.breadcrumbRoot') }}</span>
          <AppIcon name="chevronRight" :size="13" class="crumb__sep" />
          <span class="crumb__current">{{ crumb }}</span>
        </div>

        <div class="topbar__right">
          <span class="role-chip" :class="`role-chip--${roleKey(session.user?.role)}`">{{ roleLabel }}</span>

          <button
            type="button"
            class="icon-btn"
            :title="ui.locale === 'zh-CN' ? 'Switch to English' : '切换到中文'"
            :aria-label="t('shell.language')"
            @click="ui.toggleLocale()"
          >
            <span class="lang-toggle">{{ ui.locale === 'zh-CN' ? '中' : 'EN' }}</span>
          </button>

          <button
            type="button"
            class="icon-btn"
            :title="t('shell.theme')"
            :aria-label="t('shell.theme')"
            @click="ui.toggleTheme()"
          >
            <AppIcon :name="ui.isDark ? 'sun' : 'moon'" :size="18" />
          </button>

          <div class="user-menu">
            <QBtn flat dense no-caps class="user-btn" :aria-label="t('shell.signedInAs')">
              <span class="user-btn__avatar">{{ initials }}</span>
              <span class="user-btn__name">{{ session.user?.name }}</span>
              <AppIcon name="chevronDown" :size="14" />
            </QBtn>
            <QMenu anchor="bottom right" self="top right" class="user-popover">
              <QList dense>
                <QItem>
                  <QItemSection>
                    <QItemLabel caption>{{ t('shell.signedInAs') }}</QItemLabel>
                    <QItemLabel>{{ session.user?.name }}</QItemLabel>
                  </QItemSection>
                </QItem>
                <QItem>
                  <QItemSection>
                    <QItemLabel caption>{{ t('shell.source') }}</QItemLabel>
                    <QItemLabel>{{ session.user?.authSource }}</QItemLabel>
                  </QItemSection>
                </QItem>
                <QSeparator />
                <QItem v-close-popup clickable @click="signOut">
                  <QItemSection side>
                    <AppIcon name="logout" :size="16" />
                  </QItemSection>
                  <QItemSection>{{ t('shell.signOut') }}</QItemSection>
                </QItem>
              </QList>
            </QMenu>
          </div>
        </div>
      </header>

      <main class="content">
        <slot />
      </main>
    </div>
  </div>
</template>

<style scoped>
.shell {
  --sidebar-width: 248px;
  display: grid;
  grid-template-columns: var(--sidebar-width) minmax(0, 1fr);
  min-height: 100vh;
}

.shell--collapsed {
  --sidebar-width: 72px;
}

.shell__aside {
  position: sticky;
  top: 0;
  height: 100vh;
  display: flex;
  flex-direction: column;
  border-right: 1px solid var(--s3-border);
  background: var(--s3-sidebar);
  padding: 16px 12px;
  gap: 8px;
  z-index: 30;
}

.brand {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 6px 8px 16px;
  border-bottom: 1px solid var(--s3-border);
  margin-bottom: 6px;
  overflow: hidden;
}

.brand__mark {
  display: grid;
  place-items: center;
  width: 34px;
  height: 34px;
  flex: none;
  border-radius: 10px;
  background: linear-gradient(150deg, var(--s3-primary), var(--s3-primary-strong));
  color: #04120f;
  font-size: 12px;
  font-weight: 750;
  letter-spacing: -0.03em;
}

.brand__text {
  display: flex;
  flex-direction: column;
  min-width: 0;
  white-space: nowrap;
}

.brand__text strong {
  font-size: 14.5px;
  letter-spacing: -0.01em;
  color: var(--s3-text);
}

.brand__text span {
  font-size: 11.5px;
  color: var(--s3-muted);
}

.brand__badge {
  margin-left: auto;
  font-size: 10px;
  font-weight: 600;
  letter-spacing: 0.04em;
  color: var(--s3-primary);
  background: var(--s3-primary-soft);
  border: 1px solid var(--s3-primary-border);
  border-radius: 999px;
  padding: 2px 7px;
}

.nav {
  display: flex;
  flex-direction: column;
  gap: 14px;
  overflow-y: auto;
  flex: 1;
}

.nav-group {
  display: flex;
  flex-direction: column;
  gap: 3px;
}

.nav-group__label {
  padding: 4px 10px 5px;
  font-size: 10.5px;
  font-weight: 600;
  letter-spacing: 0.08em;
  text-transform: uppercase;
  color: var(--s3-muted);
  white-space: nowrap;
}

.nav-item {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  padding: 8px 10px;
  border: 1px solid transparent;
  border-radius: 9px;
  background: transparent;
  color: var(--s3-muted-strong);
  font-size: 13.5px;
  font-weight: 500;
  cursor: pointer;
  text-align: left;
  white-space: nowrap;
  transition: background 0.14s ease, color 0.14s ease;
}

.nav-item:hover {
  background: var(--s3-hover);
  color: var(--s3-text);
}

.nav-item.is-active {
  background: var(--s3-primary-soft);
  border-color: var(--s3-primary-border);
  color: var(--s3-primary);
}

.nav-item__text {
  overflow: hidden;
  text-overflow: ellipsis;
}

.aside-foot {
  border-top: 1px solid var(--s3-border);
  padding-top: 8px;
}

.aside-foot__toggle {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 8px 10px;
  border: none;
  border-radius: 9px;
  background: transparent;
  color: var(--s3-muted);
  font-size: 12.5px;
  cursor: pointer;
  white-space: nowrap;
}

.aside-foot__toggle:hover {
  background: var(--s3-hover);
  color: var(--s3-text);
}

.aside-foot__chevron {
  transition: transform 0.16s ease;
}

.shell--collapsed .aside-foot__chevron {
  transform: rotate(180deg);
}

.shell--collapsed .nav-item__text,
.shell--collapsed .nav-group__label,
.shell--collapsed .brand__text,
.shell--collapsed .brand__badge {
  display: none;
}

.shell--collapsed .nav-item {
  justify-content: center;
  padding: 9px;
}

.shell--collapsed .brand {
  justify-content: center;
}

.shell__main {
  display: flex;
  flex-direction: column;
  min-width: 0;
}

.topbar {
  position: sticky;
  top: 0;
  z-index: 20;
  display: flex;
  align-items: center;
  gap: 14px;
  height: 58px;
  padding: 0 26px;
  border-bottom: 1px solid var(--s3-border);
  background: color-mix(in oklab, var(--s3-bg) 86%, transparent);
  backdrop-filter: blur(10px);
}

.crumb {
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 13px;
  min-width: 0;
}

.crumb__root {
  color: var(--s3-muted);
}

.crumb__sep {
  color: var(--s3-muted);
}

.crumb__current {
  color: var(--s3-text);
  font-weight: 550;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.topbar__right {
  display: flex;
  align-items: center;
  gap: 6px;
  margin-left: auto;
}

.role-chip {
  font-size: 11px;
  font-weight: 600;
  padding: 3px 9px;
  border-radius: 999px;
  border: 1px solid var(--s3-border-strong);
  color: var(--s3-muted-strong);
  white-space: nowrap;
}

.role-chip--admin {
  color: var(--s3-primary);
  border-color: var(--s3-primary-border);
  background: var(--s3-primary-soft);
}

.role-chip--auditor {
  color: var(--s3-warning);
  border-color: var(--s3-warning-border);
  background: var(--s3-warning-soft);
}

.icon-btn {
  display: grid;
  place-items: center;
  width: 34px;
  height: 34px;
  border: 1px solid transparent;
  border-radius: 9px;
  background: transparent;
  color: var(--s3-muted-strong);
  cursor: pointer;
}

.icon-btn:hover {
  background: var(--s3-hover);
  color: var(--s3-text);
}

.lang-toggle {
  font-size: 11.5px;
  font-weight: 650;
  letter-spacing: 0.02em;
}

.user-btn {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 4px 8px 4px 4px;
  border-radius: 999px;
  color: var(--s3-text);
}

.user-btn:hover {
  background: var(--s3-hover);
}

.user-btn__avatar {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  border-radius: 999px;
  background: var(--s3-primary-soft);
  border: 1px solid var(--s3-primary-border);
  color: var(--s3-primary);
  font-size: 12px;
  font-weight: 700;
}

.user-btn__name {
  font-size: 13px;
  max-width: 140px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.content {
  padding: 26px;
  max-width: 1400px;
  width: 100%;
  margin: 0 auto;
  flex: 1;
}

.mobile-only {
  display: none;
}

.shell__scrim {
  display: none;
}

@media (max-width: 980px) {
  .shell {
    grid-template-columns: minmax(0, 1fr);
  }

  .shell__aside {
    position: fixed;
    left: 0;
    top: 0;
    width: 264px;
    transform: translateX(-102%);
    transition: transform 0.18s ease;
    box-shadow: var(--s3-shadow-lg);
  }

  .shell__aside.is-open {
    transform: translateX(0);
  }

  .shell__scrim {
    display: block;
    position: fixed;
    inset: 0;
    background: rgb(0 0 0 / 45%);
    z-index: 29;
  }

  .mobile-only {
    display: grid;
  }

  .topbar {
    padding: 0 16px;
  }

  .content {
    padding: 18px 16px;
  }

  .role-chip,
  .user-btn__name {
    display: none;
  }
}
</style>

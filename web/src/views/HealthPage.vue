<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'

import AppIcon from '@/components/AppIcon.vue'
import PageHeader from '@/components/PageHeader.vue'
import { api, type HealthReport } from '@/lib/api'
import { useErrorText } from '@/lib/errors'
import { formatDateTime } from '@/lib/format'

const { t, te } = useI18n()
const errorText = useErrorText()

const report = ref<HealthReport | null>(null)
const loading = ref(true)
const error = ref('')

const CHIP_CLASS: Record<string, string> = {
  healthy: 'chip--ok',
  ok: 'chip--ok',
  degraded: 'chip--warn',
  unhealthy: 'chip--danger',
  down: 'chip--danger',
}

const BADGE_CLASS: Record<string, string> = {
  healthy: 'is-ok',
  degraded: 'is-warn',
  unhealthy: 'is-danger',
}

function stateLabel(value: string): string {
  const key = `health.states.${value}`
  return te(key) ? t(key) : value
}

function checkLabel(name: string): string {
  const key = `health.checkNames.${name}`
  return te(key) ? t(key) : name
}

function chipClass(value: string): string {
  return CHIP_CLASS[value] ?? ''
}

function badgeClass(value: string): string {
  return BADGE_CLASS[value] ?? 'is-neutral'
}

function badgeIcon(value: string): string {
  return value === 'healthy' ? 'check' : 'warning'
}

async function load(): Promise<void> {
  loading.value = true
  error.value = ''
  try {
    report.value = await api.health()
  } catch (cause) {
    error.value = errorText(cause)
  } finally {
    loading.value = false
  }
}

onMounted(load)
</script>

<template>
  <PageHeader :title="t('pages.health.title')" :subtitle="t('pages.health.subtitle')">
    <template #actions>
      <button type="button" class="btn btn--ghost" :disabled="loading" @click="load">
        <AppIcon name="refresh" :size="16" />
        {{ t('common.refresh') }}
      </button>
    </template>
  </PageHeader>

  <div v-if="error" class="error-banner" role="alert">
    <AppIcon name="warning" :size="16" />
    <span>{{ error }}</span>
    <button type="button" class="btn btn--sm btn--ghost" @click="load">
      {{ t('common.retry') }}
    </button>
  </div>

  <div v-if="loading && !report" class="state-box">{{ t('common.loading') }}</div>

  <template v-else-if="report">
    <section class="panel health-summary">
      <div class="health-summary__main">
        <span class="health-summary__badge" :class="badgeClass(report.status)">
          <AppIcon :name="badgeIcon(report.status)" :size="24" />
        </span>
        <div>
          <p class="health-summary__label">{{ t('health.summaryTitle') }}</p>
          <h2 class="health-summary__state">{{ stateLabel(report.status) }}</h2>
          <p class="health-summary__hint">{{ t('health.summaryHint') }}</p>
        </div>
      </div>

      <dl class="health-facts">
        <div class="health-facts__row">
          <dt>{{ t('health.version') }}</dt>
          <dd>{{ report.version }}</dd>
        </div>
        <div class="health-facts__row">
          <dt>{{ t('health.generated') }}</dt>
          <dd>{{ formatDateTime(report.generatedAt) }}</dd>
        </div>
      </dl>
    </section>

    <section class="panel health-checks">
      <div class="panel__head">
        <h2>{{ t('health.checksTitle') }}</h2>
        <span class="panel__count">{{ t('health.checksCount', report.checks.length) }}</span>
      </div>

      <div v-if="report.checks.length === 0" class="state-box">
        <AppIcon name="pulse" :size="26" />
        <strong>{{ t('health.checksEmptyTitle') }}</strong>
        <p>{{ t('health.checksEmptyBody') }}</p>
      </div>

      <div v-else class="table-scroll">
        <table class="data-table">
          <thead>
            <tr>
              <th>{{ t('health.columnsName') }}</th>
              <th>{{ t('health.columnsStatus') }}</th>
              <th>{{ t('health.columnsDetail') }}</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="check in report.checks" :key="check.name">
              <td>
                <span class="check-name">{{ checkLabel(check.name) }}</span>
                <span class="check-id">{{ check.name }}</span>
              </td>
              <td>
                <span class="chip" :class="chipClass(check.status)">{{ stateLabel(check.status) }}</span>
              </td>
              <td class="check-detail">{{ check.detail }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </section>
  </template>
</template>

<style scoped>
.health-summary {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 24px;
  flex-wrap: wrap;
  padding: 20px 22px;
  margin-bottom: 18px;
}

.health-summary__main {
  display: flex;
  align-items: center;
  gap: 16px;
}

.health-summary__badge {
  display: grid;
  place-items: center;
  width: 52px;
  height: 52px;
  border-radius: 14px;
  border: 1px solid var(--s3-border-strong);
  color: var(--s3-muted-strong);
  background: var(--s3-panel-2);
}

.health-summary__badge.is-ok {
  color: var(--s3-primary);
  border-color: var(--s3-primary-border);
  background: var(--s3-primary-soft);
}

.health-summary__badge.is-warn {
  color: var(--s3-warning);
  border-color: var(--s3-warning-border);
  background: var(--s3-warning-soft);
}

.health-summary__badge.is-danger {
  color: var(--s3-danger);
  border-color: var(--s3-danger-border);
  background: var(--s3-danger-soft);
}

.health-summary__label {
  margin: 0;
  color: var(--s3-muted);
  font-size: 11px;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
}

.health-summary__state {
  margin: 2px 0 0;
  font-size: 21px;
  font-weight: 650;
  letter-spacing: -0.01em;
}

.health-summary__hint {
  margin: 4px 0 0;
  color: var(--s3-muted);
  font-size: 12.5px;
  max-width: 46ch;
}

.health-facts {
  display: grid;
  gap: 8px;
  margin: 0;
  min-width: 240px;
}

.health-facts__row {
  display: flex;
  align-items: baseline;
  justify-content: space-between;
  gap: 18px;
  font-size: 13px;
}

.health-facts__row dt {
  color: var(--s3-muted);
}

.health-facts__row dd {
  margin: 0;
  font-variant-numeric: tabular-nums;
}

.health-checks {
  overflow: hidden;
}

.panel__count {
  color: var(--s3-muted);
  font-size: 12.5px;
}

.check-name {
  display: block;
  font-weight: 550;
}

.check-id {
  display: block;
  color: var(--s3-muted);
  font-size: 11.5px;
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
}

.check-detail {
  color: var(--s3-muted-strong);
  max-width: 60ch;
}
</style>

<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'

import AppIcon from '@/components/AppIcon.vue'
import PageHeader from '@/components/PageHeader.vue'
import { api, type AuditEvent, type AuditPage as AuditPageResult, type AuditVerify } from '@/lib/api'
import { useErrorText } from '@/lib/errors'
import { formatCount, formatDateTime } from '@/lib/format'

type RangeKey = 'all' | '1h' | '24h' | '7d' | '30d'

const RANGES: RangeKey[] = ['all', '1h', '24h', '7d', '30d']
const PAGE_SIZE = 25
const HOUR_MS = 3_600_000
const DAY_MS = 86_400_000

const { t } = useI18n()
const errorText = useErrorText()

const events = ref<AuditEvent[]>([])
const loading = ref(true)
const loadingMore = ref(false)
const error = ref('')

const range = ref<RangeKey>('24h')
const sinceMs = ref<number | null>(null)
const hasMore = ref(false)
const cursor = ref<{ ms: number; id: number } | null>(null)

const verifying = ref(false)
const verifyResult = ref<AuditVerify | null>(null)
const verifyError = ref('')

function rangeSince(key: RangeKey): number | null {
  const now = Date.now()
  switch (key) {
    case '1h':
      return now - HOUR_MS
    case '24h':
      return now - DAY_MS
    case '7d':
      return now - 7 * DAY_MS
    case '30d':
      return now - 30 * DAY_MS
    default:
      return null
  }
}

function inRange(event: AuditEvent): boolean {
  if (sinceMs.value === null) {
    return true
  }
  const at = new Date(event.occurredAt).getTime()
  return Number.isNaN(at) || at >= sinceMs.value
}

function applyPage(page: AuditPageResult, replace: boolean): void {
  const fresh = page.events.filter(inRange)
  events.value = replace ? fresh : [...events.value, ...fresh]

  // Events arrive newest first, so once a page runs past the range start there is
  // nothing older left to load.
  const last = page.events.length > 0 ? page.events[page.events.length - 1] : undefined
  hasMore.value = page.hasMore && last !== undefined && inRange(last)
  cursor.value =
    hasMore.value && page.nextBeforeMs !== null && page.nextBeforeId !== null
      ? { ms: page.nextBeforeMs, id: page.nextBeforeId }
      : null
}

async function load(): Promise<void> {
  loading.value = true
  error.value = ''
  sinceMs.value = rangeSince(range.value)
  try {
    applyPage(await api.audit({ limit: PAGE_SIZE }), true)
  } catch (cause) {
    events.value = []
    hasMore.value = false
    cursor.value = null
    error.value = errorText(cause)
  } finally {
    loading.value = false
  }
}

async function loadMore(): Promise<void> {
  const current = cursor.value
  if (!current || loadingMore.value) {
    return
  }

  loadingMore.value = true
  error.value = ''
  try {
    applyPage(
      await api.audit({ limit: PAGE_SIZE, beforeMs: current.ms, beforeId: current.id }),
      false,
    )
  } catch (cause) {
    error.value = errorText(cause)
  } finally {
    loadingMore.value = false
  }
}

function setRange(next: RangeKey): void {
  if (next === range.value) {
    return
  }
  range.value = next
  void load()
}

async function verify(): Promise<void> {
  verifying.value = true
  verifyError.value = ''
  try {
    verifyResult.value = await api.verifyAudit()
  } catch (cause) {
    verifyError.value = errorText(cause)
  } finally {
    verifying.value = false
  }
}

function statusClass(code: number | null): string {
  if (code === null) {
    return ''
  }
  if (code < 300) {
    return 'chip--ok'
  }
  if (code < 400) {
    return ''
  }
  return code < 500 ? 'chip--warn' : 'chip--danger'
}

function verifyChip(status: string): string {
  if (status === 'ok') {
    return 'chip--ok'
  }
  return status === 'issues' ? 'chip--danger' : ''
}

function verifyLabel(status: string): string {
  if (status === 'ok') {
    return t('audit.verifyOk')
  }
  return status === 'issues' ? t('audit.verifyIssues') : t('audit.verifyEmpty')
}

onMounted(load)
</script>

<template>
  <PageHeader :title="t('pages.audit.title')" :subtitle="t('pages.audit.subtitle')">
    <template #actions>
      <button type="button" class="btn btn--ghost" :disabled="loading" @click="load">
        <AppIcon name="refresh" :size="16" />
        {{ t('common.refresh') }}
      </button>
      <button type="button" class="btn" :disabled="verifying" @click="verify">
        <AppIcon name="shield" :size="16" />
        {{ verifying ? t('audit.verifying') : t('audit.verify') }}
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

  <section class="panel verify-panel">
    <div class="panel__head">
      <h2>{{ t('audit.verifyTitle') }}</h2>
      <span v-if="verifyResult" class="chip" :class="verifyChip(verifyResult.status)">
        {{ verifyLabel(verifyResult.status) }}
      </span>
    </div>
    <div class="panel__body verify-body">
      <p v-if="verifyError" class="form-error">{{ verifyError }}</p>
      <template v-else-if="verifyResult">
        <div class="verify-figures">
          <div class="verify-figure">
            <span>{{ t('audit.verifyChecked') }}</span>
            <strong>{{ formatCount(verifyResult.checkedEvents) }}</strong>
          </div>
          <div class="verify-figure">
            <span>{{ t('audit.verifyInvalid') }}</span>
            <strong :class="{ 'is-danger': verifyResult.invalidEvents > 0 }">
              {{ formatCount(verifyResult.invalidEvents) }}
            </strong>
          </div>
          <div class="verify-figure">
            <span>{{ t('audit.verifyOldest') }}</span>
            <strong class="verify-date">
              {{ verifyResult.oldestAt ? formatDateTime(verifyResult.oldestAt) : '—' }}
            </strong>
          </div>
          <div class="verify-figure">
            <span>{{ t('audit.verifyNewest') }}</span>
            <strong class="verify-date">
              {{ verifyResult.newestAt ? formatDateTime(verifyResult.newestAt) : '—' }}
            </strong>
          </div>
        </div>
        <p v-if="verifyResult.truncated" class="verify-note verify-note--warn">
          {{ t('audit.verifyTruncated', { count: verifyResult.checkedEvents }) }}
        </p>
        <p class="verify-note">{{ verifyResult.note }}</p>
      </template>
      <p v-else class="verify-note">
        {{ verifying ? t('common.loading') : t('audit.verifyIdle') }}
      </p>
    </div>
  </section>

  <div class="toolbar audit-toolbar">
    <div class="range-group" role="group" :aria-label="t('audit.rangeLabel')">
      <button
        v-for="key in RANGES"
        :key="key"
        type="button"
        class="range-btn"
        :class="{ 'is-active': range === key }"
        @click="setRange(key)"
      >
        {{ t(`audit.ranges.${key}`) }}
      </button>
    </div>
    <span class="toolbar-count">{{ t('audit.eventsCount', events.length) }}</span>
  </div>

  <section class="panel audit-panel">
    <div v-if="loading" class="state-box">{{ t('common.loading') }}</div>

    <div v-else-if="events.length === 0 && !error" class="state-box">
      <AppIcon name="audit" :size="26" />
      <strong>{{ t('audit.emptyTitle') }}</strong>
      <p>{{ range === 'all' ? t('audit.emptyBody') : t('audit.emptyRangeBody') }}</p>
    </div>

    <template v-else-if="events.length > 0">
      <div class="table-scroll">
        <table class="data-table">
          <thead>
            <tr>
              <th>{{ t('audit.columnsTime') }}</th>
              <th>{{ t('audit.columnsActor') }}</th>
              <th>{{ t('audit.columnsAction') }}</th>
              <th>{{ t('audit.columnsTarget') }}</th>
              <th>{{ t('audit.columnsStatus') }}</th>
              <th>{{ t('audit.columnsRemote') }}</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="event in events" :key="event.id" :title="event.detailJson ?? undefined">
              <td class="muted">{{ formatDateTime(event.occurredAt) }}</td>
              <td>{{ event.actor || '—' }}</td>
              <td><code class="action">{{ event.action }}</code></td>
              <td>
                <template v-if="event.bucket">
                  <span class="target-bucket">{{ event.bucket }}</span>
                  <span v-if="event.key" class="target-key">{{ event.key }}</span>
                </template>
                <span v-else class="muted">—</span>
              </td>
              <td>
                <span class="chip" :class="statusClass(event.statusCode)">
                  {{ event.statusCode ?? '—' }}
                </span>
              </td>
              <td class="muted">{{ event.remoteAddress || '—' }}</td>
            </tr>
          </tbody>
        </table>
      </div>

      <div class="audit-foot">
        <span class="audit-foot__count">{{ t('audit.loadedCount', { count: events.length }) }}</span>
        <button
          v-if="hasMore"
          type="button"
          class="btn btn--sm btn--ghost"
          :disabled="loadingMore"
          @click="loadMore"
        >
          {{ loadingMore ? t('audit.loadingMore') : t('audit.loadMore') }}
        </button>
        <span v-else class="audit-foot__end">{{ t('audit.endOfList') }}</span>
      </div>
    </template>
  </section>
</template>

<style scoped>
.verify-panel {
  margin-bottom: 16px;
}

.verify-body {
  display: grid;
  gap: 12px;
}

.verify-figures {
  display: flex;
  gap: 34px;
  flex-wrap: wrap;
}

.verify-figure {
  display: grid;
  gap: 2px;
}

.verify-figure span {
  color: var(--s3-muted);
  font-size: 12px;
}

.verify-figure strong {
  font-size: 18px;
  font-weight: 650;
  font-variant-numeric: tabular-nums;
}

.verify-figure strong.is-danger {
  color: var(--s3-danger);
}

.verify-date {
  font-size: 13px !important;
  font-weight: 550 !important;
  white-space: nowrap;
}

.verify-note {
  margin: 0;
  color: var(--s3-muted);
  font-size: 12.5px;
}

.verify-note--warn {
  color: var(--s3-warning);
}

.audit-toolbar {
  margin-bottom: 12px;
}

.range-group {
  display: inline-flex;
  border: 1px solid var(--s3-border-strong);
  border-radius: 9px;
  overflow: hidden;
}

.range-btn {
  height: 30px;
  padding: 0 11px;
  border: none;
  background: transparent;
  color: var(--s3-muted-strong);
  font-family: inherit;
  font-size: 12.5px;
  cursor: pointer;
  white-space: nowrap;
}

.range-btn + .range-btn {
  border-left: 1px solid var(--s3-border);
}

.range-btn:hover {
  background: var(--s3-hover);
  color: var(--s3-text);
}

.range-btn.is-active {
  background: var(--s3-primary-soft);
  color: var(--s3-primary);
  font-weight: 600;
}

.toolbar-count {
  color: var(--s3-muted);
  font-size: 12.5px;
}

.audit-panel {
  overflow: hidden;
}

.action {
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
  font-size: 12px;
}

.target-bucket {
  display: block;
  font-weight: 550;
}

.target-key {
  display: block;
  color: var(--s3-muted);
  font-size: 12px;
  word-break: break-all;
}

.muted {
  color: var(--s3-muted);
  white-space: nowrap;
}

.audit-foot {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 11px 16px;
  border-top: 1px solid var(--s3-border);
}

.audit-foot__count,
.audit-foot__end {
  color: var(--s3-muted);
  font-size: 12.5px;
}
</style>

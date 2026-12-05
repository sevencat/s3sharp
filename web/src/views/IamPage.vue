<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'

import AppIcon from '@/components/AppIcon.vue'
import PageHeader from '@/components/PageHeader.vue'
import { api, type AccessKey } from '@/lib/api'
import { useErrorText } from '@/lib/errors'
import { bucketRoute, navigate } from '@/router'
import { useSessionStore } from '@/stores/session'

interface PolicyRow {
  bucket: string
  pretty: string
  error?: string
}

const { t, te } = useI18n()
const errorText = useErrorText()
const session = useSessionStore()

const loading = ref(true)
const error = ref('')
const keys = ref<AccessKey[]>([])
const policies = ref<PolicyRow[]>([])

const roleLabel = computed(() => {
  const role = session.user?.role
  return role ? t(`roles.${role}`) : '—'
})

const authSourceLabel = computed(() => {
  const source = session.user?.authSource
  if (!source) {
    return '—'
  }
  const key = `iam.sources.${source}`
  return te(key) ? t(key) : source
})

const policyCount = computed(() => policies.value.filter((row) => !row.error).length)

function statusLabel(status: string): string {
  return status === 'enabled' ? t('accessKeys.statusEnabled') : t('accessKeys.statusDisabled')
}

function prettyJson(value: string): string {
  try {
    return JSON.stringify(JSON.parse(value), null, 2)
  } catch {
    return value
  }
}

async function readPolicy(bucket: string): Promise<PolicyRow | null> {
  try {
    // Ask the bucket detail first: a policy GET without one answers 404, which
    // the browser logs as a failed resource even when the app handles it.
    const detail = await api.bucket(bucket)
    if (!detail.policyPresent) return null
    const policy = await api.policy(bucket)
    return { bucket, pretty: prettyJson(policy.document) }
  } catch (cause) {
    return { bucket, pretty: '', error: errorText(cause) }
  }
}

async function load(): Promise<void> {
  loading.value = true
  error.value = ''
  try {
    const [keyList, bucketList] = await Promise.all([api.accessKeys(), api.buckets()])
    keys.value = keyList
    const rows = await Promise.all(bucketList.map((bucket) => readPolicy(bucket.name)))
    policies.value = rows.filter((row): row is PolicyRow => row !== null)
  } catch (cause) {
    error.value = errorText(cause)
  } finally {
    loading.value = false
  }
}

onMounted(load)
</script>

<template>
  <PageHeader :title="t('pages.iam.title')" :subtitle="t('pages.iam.subtitle')">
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

  <div class="iam-grid">
    <article class="panel iam-panel">
      <header class="iam-head">
        <AppIcon name="users" :size="16" class="iam-icon" />
        <div class="iam-heading">
          <h3>{{ t('iam.identityTitle') }}</h3>
          <p class="dialog-note">{{ t('iam.identityHint') }}</p>
        </div>
      </header>
      <div class="iam-body">
        <dl class="iam-facts">
          <div>
            <dt>{{ t('iam.factUser') }}</dt>
            <dd>{{ session.user?.name ?? '—' }}</dd>
          </div>
          <div>
            <dt>{{ t('iam.factRole') }}</dt>
            <dd>{{ roleLabel }}</dd>
          </div>
          <div>
            <dt>{{ t('iam.factSource') }}</dt>
            <dd>{{ authSourceLabel }}</dd>
          </div>
        </dl>
        <p class="iam-note">
          <AppIcon name="info" :size="15" />
          <span>{{ t('iam.modelNote') }}</span>
        </p>
      </div>
    </article>

    <article class="panel iam-panel">
      <header class="iam-head">
        <AppIcon name="key" :size="16" class="iam-icon" />
        <div class="iam-heading">
          <h3>{{ t('iam.keysTitle') }}</h3>
          <p class="dialog-note">{{ t('iam.keysHint') }}</p>
        </div>
        <div class="iam-head-actions">
          <button type="button" class="btn btn--sm btn--ghost" @click="navigate({ name: 'access-keys' })">
            <AppIcon name="key" :size="14" />
            {{ t('iam.manageKeys') }}
          </button>
        </div>
      </header>
      <div class="iam-body">
        <div v-if="loading" class="iam-state">{{ t('iam.keysLoading') }}</div>
        <div v-else-if="keys.length === 0" class="iam-state iam-state--empty">
          <AppIcon name="info" :size="16" />
          <span>{{ t('iam.keysEmpty') }}</span>
        </div>
        <div v-else class="table-scroll">
          <table class="data-table iam-table">
            <thead>
              <tr>
                <th>{{ t('accessKeys.columnsKey') }}</th>
                <th>{{ t('accessKeys.columnsDescription') }}</th>
                <th>{{ t('accessKeys.columnsStatus') }}</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="key in keys" :key="key.accessKeyId">
                <td>
                  <span class="key-cell">
                    <span class="key-id">{{ key.accessKeyId }}</span>
                    <span v-if="key.isRoot" class="chip chip--warn">
                      {{ t('accessKeys.rootBadge') }}
                    </span>
                  </span>
                </td>
                <td class="muted">{{ key.description || '—' }}</td>
                <td>
                  <span class="chip" :class="{ 'chip--ok': key.status === 'enabled' }">
                    {{ statusLabel(key.status) }}
                  </span>
                </td>
              </tr>
            </tbody>
          </table>
        </div>
      </div>
    </article>
  </div>

  <article class="panel iam-panel">
    <header class="iam-head">
      <AppIcon name="shield" :size="16" class="iam-icon" />
      <div class="iam-heading">
        <h3>{{ t('iam.policiesTitle') }}</h3>
        <p class="dialog-note">{{ t('iam.policiesHint') }}</p>
      </div>
      <span v-if="!loading && !error" class="chip">
        {{ t('iam.policiesCount', policyCount) }}
      </span>
    </header>
    <div class="iam-body">
      <div v-if="loading" class="iam-state">{{ t('iam.policiesLoading') }}</div>
      <div v-else-if="policies.length === 0" class="iam-state iam-state--empty">
        <AppIcon name="info" :size="16" />
        <span>{{ t('iam.policiesEmpty') }}</span>
      </div>
      <div v-else class="iam-policy-list">
        <section v-for="row in policies" :key="row.bucket" class="iam-policy">
          <div class="iam-policy__head">
            <button
              type="button"
              class="link-btn"
              @click="navigate(bucketRoute(row.bucket))"
            >
              {{ row.bucket }}
            </button>
            <span class="iam-policy__badge">{{ t('iam.policyReadOnly') }}</span>
          </div>
          <p v-if="row.error" class="form-error">{{ row.error }}</p>
          <pre v-else class="code-block">{{ row.pretty }}</pre>
        </section>
      </div>
    </div>
  </article>
</template>

<style scoped>
.iam-grid {
  display: grid;
  grid-template-columns: minmax(0, 1fr) minmax(0, 1.25fr);
  gap: 16px;
  margin-bottom: 16px;
}

@media (max-width: 1000px) {
  .iam-grid {
    grid-template-columns: minmax(0, 1fr);
  }
}

.iam-panel {
  overflow: hidden;
}

.iam-head {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  padding: 13px 15px;
  border-bottom: 1px solid var(--s3-border);
}

.iam-icon {
  flex: none;
  margin-top: 2px;
  color: var(--s3-muted);
}

.iam-heading {
  flex: 1;
  min-width: 0;
}

.iam-heading h3 {
  margin: 0;
  font-size: 13.5px;
  font-weight: 620;
}

.iam-heading .dialog-note {
  margin-top: 2px;
}

.iam-head-actions {
  flex: none;
}

.iam-body {
  display: flex;
  flex-direction: column;
  gap: 12px;
  min-width: 0;
  padding: 14px 15px;
}

.iam-facts {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(140px, 1fr));
  gap: 12px;
  margin: 0;
}

.iam-facts dt {
  color: var(--s3-muted);
  font-size: 11px;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
}

.iam-facts dd {
  margin: 3px 0 0;
  font-size: 13px;
}

.iam-note {
  display: flex;
  gap: 8px;
  margin: 0;
  padding: 9px 11px;
  border: 1px solid var(--s3-border);
  border-radius: 8px;
  background: var(--s3-panel-2);
  color: var(--s3-muted);
  font-size: 12px;
  line-height: 1.5;
}

.iam-note svg {
  flex: none;
  margin-top: 1px;
}

.iam-state {
  color: var(--s3-muted);
  font-size: 12.5px;
}

.iam-state--empty {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 0;
}

.iam-table thead th {
  padding: 8px 10px;
}

.iam-table tbody td {
  padding: 9px 10px;
}

.iam-table thead th:first-child,
.iam-table tbody td:first-child {
  padding-left: 0;
}

.key-cell {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
}

.key-id {
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
  font-size: 12.5px;
  font-weight: 550;
}

.muted {
  color: var(--s3-muted);
}

.iam-policy-list {
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.iam-policy__head {
  display: flex;
  align-items: center;
  gap: 10px;
  margin-bottom: 7px;
}

.iam-policy__badge {
  color: var(--s3-muted);
  font-size: 11px;
}

.code-block {
  margin: 0;
  padding: 12px 13px;
  max-height: 260px;
  border: 1px solid var(--s3-border);
  border-radius: 9px;
  background: var(--s3-panel-2);
  color: var(--s3-text);
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
  font-size: 12px;
  line-height: 1.55;
  overflow: auto;
}
</style>

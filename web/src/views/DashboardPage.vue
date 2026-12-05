<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'

import AppIcon from '@/components/AppIcon.vue'
import PageHeader from '@/components/PageHeader.vue'
import StatCard from '@/components/StatCard.vue'
import { api, type BucketSummary, type Overview } from '@/lib/api'
import { useErrorText } from '@/lib/errors'
import { formatBytes, formatCount, formatDateTime } from '@/lib/format'
import { bucketRoute, navigate } from '@/router'

const { t, te } = useI18n()
const errorText = useErrorText()

const overview = ref<Overview | null>(null)
const buckets = ref<BucketSummary[]>([])
const loading = ref(true)
const error = ref('')

function versioningLabel(value: string): string {
  const key = `versioningStates.${value}`
  return te(key) ? t(key) : value
}

async function load(): Promise<void> {
  loading.value = true
  error.value = ''
  try {
    const [summary, list] = await Promise.all([api.overview(), api.buckets()])
    overview.value = summary
    buckets.value = list
  } catch (cause) {
    error.value = errorText(cause)
  } finally {
    loading.value = false
  }
}

onMounted(load)
</script>

<template>
  <PageHeader :title="t('pages.dashboard.title')" :subtitle="t('pages.dashboard.subtitle')">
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

  <div class="stat-grid">
    <StatCard
      :label="t('dashboard.statsBuckets')"
      :value="formatCount(overview?.bucketCount)"
      icon="bucket"
    />
    <StatCard
      :label="t('dashboard.statsObjects')"
      :value="formatCount(overview?.objectCount)"
      icon="file"
    />
    <StatCard
      :label="t('dashboard.statsBytes')"
      :value="formatBytes(overview?.totalBytes)"
      icon="server"
      tone="accent"
    />
    <StatCard
      :label="t('dashboard.statsVersion')"
      :value="overview?.version ?? '—'"
      icon="settings"
    />
  </div>

  <section class="panel dashboard-panel">
    <div class="panel__head">
      <h2>{{ t('dashboard.bucketsPanel') }}</h2>
      <span class="panel__count">{{ t('common.total', { count: buckets.length }) }}</span>
    </div>

    <div v-if="loading && !overview" class="state-box">{{ t('common.loading') }}</div>

    <div v-else-if="buckets.length === 0" class="state-box">
      <AppIcon name="bucket" :size="26" />
      <strong>{{ t('dashboard.emptyTitle') }}</strong>
      <p>{{ t('dashboard.emptyBody') }}</p>
      <button type="button" class="btn" @click="navigate({ name: 'buckets' })">
        {{ t('dashboard.emptyCta') }}
      </button>
    </div>

    <div v-else class="table-scroll">
      <table class="data-table">
        <thead>
          <tr>
            <th>{{ t('buckets.columnsName') }}</th>
            <th>{{ t('buckets.columnsVersioning') }}</th>
            <th class="num">{{ t('buckets.columnsObjects') }}</th>
            <th class="num">{{ t('buckets.columnsSize') }}</th>
            <th>{{ t('buckets.columnsCreated') }}</th>
          </tr>
        </thead>
        <tbody>
          <tr
            v-for="bucket in buckets"
            :key="bucket.name"
            class="is-clickable"
            @click="navigate(bucketRoute(bucket.name))"
          >
            <td>
              <button type="button" class="link-btn" @click.stop="navigate(bucketRoute(bucket.name))">
                {{ bucket.name }}
              </button>
            </td>
            <td>
              <span class="chip" :class="{ 'chip--ok': bucket.versioning === 'enabled' }">
                {{ versioningLabel(bucket.versioning) }}
              </span>
            </td>
            <td class="num">{{ formatCount(bucket.objectCount) }}</td>
            <td class="num">{{ formatBytes(bucket.totalBytes) }}</td>
            <td class="muted">{{ formatDateTime(bucket.createdAt) }}</td>
          </tr>
        </tbody>
      </table>
    </div>
  </section>
</template>

<style scoped>
.stat-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(190px, 1fr));
  gap: 14px;
  margin-bottom: 20px;
}

.dashboard-panel {
  overflow: hidden;
}

.panel__count {
  color: var(--s3-muted);
  font-size: 12.5px;
}

.muted {
  color: var(--s3-muted);
  white-space: nowrap;
}
</style>

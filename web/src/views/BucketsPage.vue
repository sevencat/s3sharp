<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { Notify, QCheckbox, QDialog, QInput } from 'quasar'

import AppIcon from '@/components/AppIcon.vue'
import PageHeader from '@/components/PageHeader.vue'
import { api, type BucketSummary } from '@/lib/api'
import { useErrorText } from '@/lib/errors'
import { formatBytes, formatCount, formatDateTime } from '@/lib/format'
import { bucketRoute, navigate } from '@/router'
import { useSessionStore } from '@/stores/session'

const { t, te } = useI18n()
const errorText = useErrorText()
const session = useSessionStore()

const buckets = ref<BucketSummary[]>([])
const loading = ref(true)
const error = ref('')
const filter = ref('')

const canOperate = computed(() => session.canOperate)

const filtered = computed(() => {
  const needle = filter.value.trim().toLowerCase()
  if (!needle) {
    return buckets.value
  }
  return buckets.value.filter((bucket) => bucket.name.toLowerCase().includes(needle))
})

const createOpen = ref(false)
const createName = ref('')
const createBusy = ref(false)
const createError = ref('')

const deleteOpen = ref(false)
const deleteTarget = ref<BucketSummary | null>(null)
const deleteForce = ref(false)
const deleteBusy = ref(false)
const deleteError = ref('')

const BUCKET_NAME = /^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$/

function versioningLabel(value: string): string {
  const key = `versioningStates.${value}`
  return te(key) ? t(key) : value
}

async function load(): Promise<void> {
  loading.value = true
  error.value = ''
  try {
    buckets.value = await api.buckets()
  } catch (cause) {
    error.value = errorText(cause)
  } finally {
    loading.value = false
  }
}

function openCreate(): void {
  createName.value = ''
  createError.value = ''
  createBusy.value = false
  createOpen.value = true
}

async function create(): Promise<void> {
  const name = createName.value.trim()
  if (!BUCKET_NAME.test(name)) {
    createError.value = t('buckets.createInvalid')
    return
  }

  createBusy.value = true
  createError.value = ''
  try {
    await api.createBucket(name)
    createOpen.value = false
    Notify.create({ type: 'positive', message: t('buckets.created', { name }) })
    await load()
    navigate(bucketRoute(name))
  } catch (cause) {
    createError.value = errorText(cause)
  } finally {
    createBusy.value = false
  }
}

function askDelete(bucket: BucketSummary): void {
  deleteTarget.value = bucket
  deleteForce.value = false
  deleteError.value = ''
  deleteBusy.value = false
  deleteOpen.value = true
}

async function confirmDelete(): Promise<void> {
  const target = deleteTarget.value
  if (!target) {
    return
  }

  deleteBusy.value = true
  deleteError.value = ''
  try {
    await api.deleteBucket(target.name, deleteForce.value)
    deleteOpen.value = false
    Notify.create({ type: 'positive', message: t('buckets.deleted', { name: target.name }) })
    await load()
  } catch (cause) {
    deleteError.value = errorText(cause)
  } finally {
    deleteBusy.value = false
  }
}

onMounted(load)
</script>

<template>
  <PageHeader :title="t('pages.buckets.title')" :subtitle="t('pages.buckets.subtitle')">
    <template #actions>
      <button type="button" class="btn btn--ghost" :disabled="loading" @click="load">
        <AppIcon name="refresh" :size="16" />
        {{ t('common.refresh') }}
      </button>
      <button v-if="canOperate" type="button" class="btn btn--primary" @click="openCreate">
        <AppIcon name="plus" :size="16" />
        {{ t('buckets.newBucket') }}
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

  <div class="toolbar buckets-toolbar">
    <QInput
      v-model="filter"
      class="search-field"
      dense
      outlined
      clearable
      :placeholder="t('buckets.searchPlaceholder')"
    >
      <template #prepend>
        <AppIcon name="search" :size="16" />
      </template>
    </QInput>
    <span class="toolbar-count">{{ t('common.total', { count: filtered.length }) }}</span>
  </div>

  <section class="panel buckets-panel">
    <div v-if="loading" class="state-box">{{ t('common.loading') }}</div>

    <div v-else-if="buckets.length === 0" class="state-box">
      <AppIcon name="bucket" :size="26" />
      <strong>{{ t('buckets.emptyTitle') }}</strong>
      <p>{{ t('buckets.emptyBody') }}</p>
      <button v-if="canOperate" type="button" class="btn btn--primary" @click="openCreate">
        {{ t('buckets.newBucket') }}
      </button>
    </div>

    <div v-else-if="filtered.length === 0" class="state-box">
      <strong>{{ t('common.empty') }}</strong>
      <p>{{ t('buckets.searchPlaceholder') }}</p>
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
            <th class="actions-col" />
          </tr>
        </thead>
        <tbody>
          <tr
            v-for="bucket in filtered"
            :key="bucket.name"
            class="is-clickable"
            @click="navigate(bucketRoute(bucket.name))"
          >
            <td>
              <button
                type="button"
                class="link-btn"
                @click.stop="navigate(bucketRoute(bucket.name))"
              >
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
            <td class="actions-col">
              <button
                v-if="canOperate"
                type="button"
                class="icon-action icon-action--danger"
                :title="t('common.delete')"
                :aria-label="t('common.delete')"
                @click.stop="askDelete(bucket)"
              >
                <AppIcon name="trash" :size="16" />
              </button>
            </td>
          </tr>
        </tbody>
      </table>
    </div>
  </section>

  <QDialog v-model="createOpen">
    <form class="dialog-card" @submit.prevent="create">
      <div class="dialog-card__head">
        <h2>{{ t('buckets.createTitle') }}</h2>
        <button
          type="button"
          class="icon-action"
          :aria-label="t('common.close')"
          @click="createOpen = false"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>
      <div class="dialog-card__body">
        <QInput
          v-model="createName"
          outlined
          dense
          maxlength="63"
          :label="t('buckets.createName')"
          :hint="t('buckets.createHint')"
        />
        <p v-if="createError" class="form-error">{{ createError }}</p>
      </div>
      <div class="dialog-card__foot">
        <button type="button" class="btn btn--ghost" @click="createOpen = false">
          {{ t('common.cancel') }}
        </button>
        <button type="submit" class="btn btn--primary" :disabled="createBusy">
          {{ createBusy ? t('common.loading') : t('buckets.createSubmit') }}
        </button>
      </div>
    </form>
  </QDialog>

  <QDialog v-model="deleteOpen">
    <form class="dialog-card" @submit.prevent="confirmDelete">
      <div class="dialog-card__head">
        <h2>{{ t('buckets.deleteTitle') }}</h2>
        <button
          type="button"
          class="icon-action"
          :aria-label="t('common.close')"
          @click="deleteOpen = false"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>
      <div class="dialog-card__body">
        <p class="dialog-note">
          {{ t('buckets.deleteBody', { name: deleteTarget?.name ?? '' }) }}
        </p>
        <template v-if="(deleteTarget?.objectCount ?? 0) > 0">
          <QCheckbox v-model="deleteForce" :label="t('buckets.deleteForce')" />
          <p class="dialog-note">
            {{ t('buckets.deleteForceHint', { count: deleteTarget?.objectCount ?? 0 }) }}
          </p>
        </template>
        <p v-if="deleteError" class="form-error">{{ deleteError }}</p>
      </div>
      <div class="dialog-card__foot">
        <button type="button" class="btn btn--ghost" @click="deleteOpen = false">
          {{ t('common.cancel') }}
        </button>
        <button type="submit" class="btn btn--danger" :disabled="deleteBusy">
          {{ deleteBusy ? t('common.loading') : t('common.delete') }}
        </button>
      </div>
    </form>
  </QDialog>
</template>

<style scoped>
.buckets-toolbar {
  margin-bottom: 14px;
}

.search-field {
  width: min(280px, 100%);
}

.toolbar-count {
  color: var(--s3-muted);
  font-size: 12.5px;
}

.buckets-panel {
  overflow: hidden;
}

.muted {
  color: var(--s3-muted);
  white-space: nowrap;
}
</style>

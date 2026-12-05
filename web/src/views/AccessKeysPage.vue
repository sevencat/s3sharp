<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { Notify, QDialog, QInput } from 'quasar'

import AppIcon from '@/components/AppIcon.vue'
import PageHeader from '@/components/PageHeader.vue'
import { api, type AccessKey, type AccessKeySecret } from '@/lib/api'
import { useErrorText } from '@/lib/errors'
import { formatDateTime } from '@/lib/format'

const { t } = useI18n()
const errorText = useErrorText()

const keys = ref<AccessKey[]>([])
const loading = ref(true)
const error = ref('')
const filter = ref('')

const filtered = computed(() => {
  const needle = filter.value.trim().toLowerCase()
  if (!needle) {
    return keys.value
  }
  return keys.value.filter(
    (key) =>
      key.accessKeyId.toLowerCase().includes(needle) ||
      (key.description ?? '').toLowerCase().includes(needle),
  )
})

const rootPresent = computed(() => keys.value.some((key) => key.isRoot))

const createOpen = ref(false)
const createDescription = ref('')
const createExpiry = ref('')
const createBusy = ref(false)
const createError = ref('')

const rotateOpen = ref(false)
const rotateTarget = ref<AccessKey | null>(null)
const rotateBusy = ref(false)
const rotateError = ref('')

const deleteOpen = ref(false)
const deleteTarget = ref<AccessKey | null>(null)
const deleteBusy = ref(false)
const deleteError = ref('')

const revealOpen = ref(false)
const revealMode = ref<'created' | 'rotated'>('created')
const revealed = ref<AccessKeySecret | null>(null)
const secretCopied = ref(false)

function statusLabel(status: string): string {
  return status === 'enabled' ? t('accessKeys.statusEnabled') : t('accessKeys.statusDisabled')
}

async function load(): Promise<void> {
  loading.value = true
  error.value = ''
  try {
    keys.value = await api.accessKeys()
  } catch (cause) {
    error.value = errorText(cause)
  } finally {
    loading.value = false
  }
}

function openCreate(): void {
  createDescription.value = ''
  createExpiry.value = ''
  createBusy.value = false
  createError.value = ''
  createOpen.value = true
}

async function create(): Promise<void> {
  const expiry = createExpiry.value.trim()
  if (expiry && expiry < new Date().toISOString().slice(0, 10)) {
    createError.value = t('accessKeys.expiryPast')
    return
  }

  createBusy.value = true
  createError.value = ''
  try {
    const created = await api.createAccessKey(
      createDescription.value.trim() || undefined,
      expiry ? new Date(`${expiry}T23:59:59`).toISOString() : undefined,
    )
    createOpen.value = false
    reveal(created, 'created')
    await load()
  } catch (cause) {
    createError.value = errorText(cause)
  } finally {
    createBusy.value = false
  }
}

function reveal(key: AccessKeySecret, mode: 'created' | 'rotated'): void {
  revealMode.value = mode
  revealed.value = key
  secretCopied.value = false
  revealOpen.value = true
}

function closeReveal(): void {
  revealOpen.value = false
}

function onRevealHidden(): void {
  revealed.value = null
  secretCopied.value = false
}

async function copySecret(): Promise<void> {
  const value = revealed.value?.secretAccessKey
  if (!value) {
    return
  }
  try {
    await navigator.clipboard.writeText(value)
    secretCopied.value = true
    Notify.create({ type: 'positive', message: t('common.copied') })
  } catch {
    Notify.create({ type: 'negative', message: t('accessKeys.copyFailed') })
  }
}

function askRotate(key: AccessKey): void {
  rotateTarget.value = key
  rotateError.value = ''
  rotateBusy.value = false
  rotateOpen.value = true
}

async function confirmRotate(): Promise<void> {
  const target = rotateTarget.value
  if (!target) {
    return
  }

  rotateBusy.value = true
  rotateError.value = ''
  try {
    const rotated = await api.rotateAccessKey(target.accessKeyId)
    rotateOpen.value = false
    reveal(rotated, 'rotated')
    await load()
  } catch (cause) {
    rotateError.value = errorText(cause)
  } finally {
    rotateBusy.value = false
  }
}

function askDelete(key: AccessKey): void {
  deleteTarget.value = key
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
    await api.deleteAccessKey(target.accessKeyId)
    deleteOpen.value = false
    Notify.create({
      type: 'positive',
      message: t('accessKeys.deleted', { id: target.accessKeyId }),
    })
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
  <PageHeader :title="t('pages.accessKeys.title')" :subtitle="t('pages.accessKeys.subtitle')">
    <template #actions>
      <button type="button" class="btn btn--ghost" :disabled="loading" @click="load">
        <AppIcon name="refresh" :size="16" />
        {{ t('common.refresh') }}
      </button>
      <button type="button" class="btn btn--primary" @click="openCreate">
        <AppIcon name="plus" :size="16" />
        {{ t('accessKeys.newKey') }}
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

  <div class="toolbar keys-toolbar">
    <QInput
      v-model="filter"
      class="search-field"
      dense
      outlined
      clearable
      :placeholder="t('accessKeys.searchPlaceholder')"
    >
      <template #prepend>
        <AppIcon name="search" :size="16" />
      </template>
    </QInput>
    <span class="toolbar-count">{{ t('common.total', { count: filtered.length }) }}</span>
  </div>

  <section class="panel keys-panel">
    <div v-if="loading" class="state-box">{{ t('common.loading') }}</div>

    <div v-else-if="keys.length === 0" class="state-box">
      <AppIcon name="key" :size="26" />
      <strong>{{ t('accessKeys.emptyTitle') }}</strong>
      <p>{{ t('accessKeys.emptyBody') }}</p>
      <button type="button" class="btn btn--primary" @click="openCreate">
        {{ t('accessKeys.newKey') }}
      </button>
    </div>

    <div v-else-if="filtered.length === 0" class="state-box">
      <strong>{{ t('common.empty') }}</strong>
      <p>{{ t('accessKeys.searchPlaceholder') }}</p>
    </div>

    <div v-else class="table-scroll">
      <table class="data-table">
        <thead>
          <tr>
            <th>{{ t('accessKeys.columnsKey') }}</th>
            <th>{{ t('accessKeys.columnsDescription') }}</th>
            <th>{{ t('accessKeys.columnsStatus') }}</th>
            <th>{{ t('accessKeys.columnsCreated') }}</th>
            <th>{{ t('accessKeys.columnsExpires') }}</th>
            <th class="actions-col" />
          </tr>
        </thead>
        <tbody>
          <tr v-for="key in filtered" :key="key.accessKeyId">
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
            <td class="muted">{{ formatDateTime(key.createdAt) }}</td>
            <td class="muted">
              {{ key.expiresAt ? formatDateTime(key.expiresAt) : t('accessKeys.neverExpires') }}
            </td>
            <td class="actions-col">
              <span class="row-actions">
                <button
                  type="button"
                  class="icon-action"
                  :disabled="key.isRoot"
                  :title="t('accessKeys.rotate')"
                  :aria-label="t('accessKeys.rotate')"
                  @click.stop="askRotate(key)"
                >
                  <AppIcon name="refresh" :size="16" />
                </button>
                <button
                  type="button"
                  class="icon-action icon-action--danger"
                  :disabled="key.isRoot"
                  :title="t('common.delete')"
                  :aria-label="t('common.delete')"
                  @click.stop="askDelete(key)"
                >
                  <AppIcon name="trash" :size="16" />
                </button>
              </span>
            </td>
          </tr>
        </tbody>
      </table>
      <p v-if="rootPresent" class="dialog-note keys-note">
        {{ t('accessKeys.rootImmutable') }}
      </p>
    </div>
  </section>

  <QDialog v-model="createOpen">
    <form class="dialog-card" @submit.prevent="create">
      <div class="dialog-card__head">
        <h2>{{ t('accessKeys.createTitle') }}</h2>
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
          v-model="createDescription"
          outlined
          dense
          maxlength="256"
          :label="t('accessKeys.createDescription')"
          :hint="t('accessKeys.createDescriptionHint')"
        />
        <QInput
          v-model="createExpiry"
          outlined
          dense
          type="date"
          :label="t('accessKeys.createExpiry')"
          :hint="t('accessKeys.createExpiryHint')"
        />
        <p v-if="createError" class="form-error">{{ createError }}</p>
      </div>
      <div class="dialog-card__foot">
        <button type="button" class="btn btn--ghost" @click="createOpen = false">
          {{ t('common.cancel') }}
        </button>
        <button type="submit" class="btn btn--primary" :disabled="createBusy">
          {{ createBusy ? t('common.loading') : t('accessKeys.createSubmit') }}
        </button>
      </div>
    </form>
  </QDialog>

  <QDialog v-model="revealOpen" @hide="onRevealHidden">
    <div v-if="revealed" class="dialog-card">
      <div class="dialog-card__head">
        <h2>
          {{
            revealMode === 'rotated'
              ? t('accessKeys.revealTitleRotated')
              : t('accessKeys.revealTitleCreated')
          }}
        </h2>
      </div>
      <div class="dialog-card__body">
        <p class="dialog-note">{{ t('accessKeys.revealWarning') }}</p>
        <div class="secret-field">
          <span class="secret-label">{{ t('accessKeys.secretKeyLabel') }}</span>
          <code class="secret-id">{{ revealed.accessKeyId }}</code>
        </div>
        <div class="secret-field">
          <span class="secret-label">{{ t('accessKeys.secretLabel') }}</span>
          <div class="secret-value">
            <code>{{ revealed.secretAccessKey }}</code>
            <button type="button" class="btn btn--sm btn--ghost" @click="copySecret">
              <AppIcon :name="secretCopied ? 'check' : 'copy'" :size="14" />
              {{ secretCopied ? t('common.copied') : t('common.copy') }}
            </button>
          </div>
        </div>
      </div>
      <div class="dialog-card__foot">
        <button type="button" class="btn btn--primary" @click="closeReveal">
          {{ t('accessKeys.revealDone') }}
        </button>
      </div>
    </div>
  </QDialog>

  <QDialog v-model="rotateOpen">
    <form class="dialog-card" @submit.prevent="confirmRotate">
      <div class="dialog-card__head">
        <h2>{{ t('accessKeys.rotateTitle') }}</h2>
        <button
          type="button"
          class="icon-action"
          :aria-label="t('common.close')"
          @click="rotateOpen = false"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>
      <div class="dialog-card__body">
        <p class="dialog-note">
          {{ t('accessKeys.rotateBody', { id: rotateTarget?.accessKeyId ?? '' }) }}
        </p>
        <p v-if="rotateError" class="form-error">{{ rotateError }}</p>
      </div>
      <div class="dialog-card__foot">
        <button type="button" class="btn btn--ghost" @click="rotateOpen = false">
          {{ t('common.cancel') }}
        </button>
        <button type="submit" class="btn btn--primary" :disabled="rotateBusy">
          {{ rotateBusy ? t('common.loading') : t('accessKeys.rotateSubmit') }}
        </button>
      </div>
    </form>
  </QDialog>

  <QDialog v-model="deleteOpen">
    <form class="dialog-card" @submit.prevent="confirmDelete">
      <div class="dialog-card__head">
        <h2>{{ t('accessKeys.deleteTitle') }}</h2>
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
          {{ t('accessKeys.deleteBody', { id: deleteTarget?.accessKeyId ?? '' }) }}
        </p>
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
.keys-toolbar {
  margin-bottom: 14px;
}

.search-field {
  width: min(300px, 100%);
}

.toolbar-count {
  color: var(--s3-muted);
  font-size: 12.5px;
}

.keys-panel {
  overflow: hidden;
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
  white-space: nowrap;
}

.row-actions {
  display: inline-flex;
  justify-content: flex-end;
  gap: 4px;
}

.keys-note {
  padding: 11px 14px;
  border-top: 1px solid var(--s3-border);
}

.secret-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.secret-label {
  color: var(--s3-muted);
  font-size: 11px;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
}

.secret-id {
  padding: 8px 11px;
  border: 1px solid var(--s3-border);
  border-radius: 8px;
  background: var(--s3-panel-2);
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
  font-size: 12.5px;
  overflow-wrap: anywhere;
}

.secret-value {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 7px 8px 7px 11px;
  border: 1px solid var(--s3-border-strong);
  border-radius: 8px;
  background: var(--s3-panel-2);
}

.secret-value code {
  flex: 1;
  min-width: 0;
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
  font-size: 12.5px;
  overflow-wrap: anywhere;
}
</style>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { Notify, QCheckbox, QDialog, QInput } from 'quasar'

import AppIcon from '@/components/AppIcon.vue'
import PageHeader from '@/components/PageHeader.vue'
import {
  api,
  ApiError,
  type BucketDetail,
  type LifecycleRule,
  type LifecycleRuleInput,
  type ObjectDetail,
  type ObjectSummary,
  type VersioningInfo,
} from '@/lib/api'
import { useErrorText } from '@/lib/errors'
import { formatBytes, formatCount, formatDateTime } from '@/lib/format'
import {
  downloadObject,
  uploadFile as uploadObjectFile,
  type UploadProgress,
} from '@/lib/upload'
import { navigate } from '@/router'
import { useSessionStore } from '@/stores/session'

const PAGE_SIZE = 200

const props = defineProps<{ bucket: string }>()

const { t, te } = useI18n()
const errorText = useErrorText()
const session = useSessionStore()

const canOperate = computed(() => session.canOperate)

const detail = ref<BucketDetail | null>(null)
const loading = ref(true)
const loadError = ref('')
const notFound = ref(false)

const prefix = ref('')
const objects = ref<ObjectSummary[]>([])
const folders = ref<string[]>([])
const nextToken = ref<string | null>(null)
const listLoading = ref(false)
const listError = ref('')

const selected = ref<string[]>([])
const selectionSet = computed(() => new Set(selected.value))
const allSelected = computed(
  () => objects.value.length > 0 && objects.value.every((object) => selectionSet.value.has(object.key)),
)
const someSelected = computed(() => objects.value.some((object) => selectionSet.value.has(object.key)))

const prefixParts = computed(() => prefix.value.split('/').filter(Boolean))

const detailOpen = ref(false)
const detailKey = ref('')
const detailData = ref<ObjectDetail | null>(null)
const detailLoading = ref(false)
const detailError = ref('')
const metadataEntries = computed(() => Object.entries(detailData.value?.metadata ?? {}))

const deleteOpen = ref(false)
const deleteTarget = ref<ObjectSummary | ObjectDetail | null>(null)
const deleteBusy = ref(false)
const deleteError = ref('')

const batchOpen = ref(false)
const batchBusy = ref(false)
const batchError = ref('')

const uploadOpen = ref(false)
const pickedFile = ref<File | null>(null)
const uploadKey = ref('')
const uploadError = ref('')
const uploadBusy = ref(false)
const progress = ref<UploadProgress | null>(null)
const uploadController = ref<AbortController | null>(null)
const fileInput = ref<HTMLInputElement | null>(null)

const policyDocument = ref<string | null>(null)
const policyLoading = ref(true)
const policyError = ref('')
const policyOpen = ref(false)
const policyDraft = ref('')
const policyBusy = ref(false)
const policyFormError = ref('')
const policyDeleteOpen = ref(false)
const policyDeleteBusy = ref(false)
const policyDeleteError = ref('')

const policyPresent = computed(() => policyDocument.value !== null)
const policyPretty = computed(() => (policyDocument.value ? prettyJson(policyDocument.value) : ''))

const lifecycleRules = ref<LifecycleRule[]>([])
const lifecycleLoading = ref(true)
const lifecycleError = ref('')
const ruleOpen = ref(false)
const ruleEditingId = ref<string | null>(null)
const ruleId = ref('')
const ruleEnabled = ref(true)
const rulePrefix = ref('')
const ruleDays = ref('')
const ruleBusy = ref(false)
const ruleFormError = ref('')
const ruleDeleteOpen = ref(false)
const ruleDeleteTarget = ref<LifecycleRule | null>(null)
const ruleDeleteBusy = ref(false)
const ruleDeleteError = ref('')

const versioning = ref<VersioningInfo | null>(null)
const versioningLoading = ref(true)
const versioningError = ref('')

const uploadPercent = computed(() => {
  const current = progress.value
  if (!current || current.total <= 0) {
    return 0
  }
  return Math.min(100, Math.round((current.loaded / current.total) * 100))
})

const uploadStatus = computed(() => {
  const current = progress.value
  if (!current) {
    return ''
  }
  if (current.phase === 'single') {
    return t('bucket.uploadSingle')
  }
  return t('bucket.uploadProgress', {
    percent: uploadPercent.value,
    part: current.part,
    parts: current.parts,
  })
})

let detailGeneration = 0
let listGeneration = 0
let objectGeneration = 0
let policyGeneration = 0
let lifecycleGeneration = 0
let versioningGeneration = 0

function versioningLabel(value: string): string {
  const key = `versioningStates.${value}`
  return te(key) ? t(key) : value
}

function valueOrDash(value: string | null | undefined): string {
  return value && value.trim() ? value : '—'
}

function noSuchBucket(cause: unknown): boolean {
  return cause instanceof ApiError && (cause.code === 'no_such_bucket' || cause.status === 404)
}

function isMissingPolicy(cause: unknown): boolean {
  return cause instanceof ApiError && cause.code === 'no_such_bucket_policy'
}

function prettyJson(value: string): string {
  try {
    return JSON.stringify(JSON.parse(value), null, 2)
  } catch {
    return value
  }
}

function starterPolicy(): string {
  return JSON.stringify(
    {
      Version: '2012-10-17',
      Statement: [
        {
          Effect: 'Allow',
          Action: ['s3:GetObject'],
          Resource: [`arn:aws:s3:::${props.bucket}/*`],
        },
      ],
    },
    null,
    2,
  )
}

function displayName(key: string): string {
  return prefix.value && key.startsWith(prefix.value) ? key.slice(prefix.value.length) : key
}

function folderName(value: string): string {
  const trimmed =
    prefix.value && value.startsWith(prefix.value) ? value.slice(prefix.value.length) : value
  return trimmed.replace(/\/$/, '')
}

function crumbPrefix(index: number): string {
  return prefixParts.value.slice(0, index + 1).join('/') + '/'
}

async function loadDetail(): Promise<void> {
  const generation = ++detailGeneration
  try {
    const info = await api.bucket(props.bucket)
    if (generation !== detailGeneration) {
      return
    }
    detail.value = info
    notFound.value = false
  } catch (cause) {
    if (generation !== detailGeneration) {
      return
    }
    detail.value = null
    if (noSuchBucket(cause)) {
      notFound.value = true
    } else {
      loadError.value = errorText(cause)
    }
  }
}

async function loadObjects(reset: boolean): Promise<void> {
  if (!reset && !nextToken.value) {
    return
  }

  const generation = ++listGeneration
  const token = reset ? null : nextToken.value
  listLoading.value = true
  listError.value = ''

  try {
    const page = await api.objects(props.bucket, {
      prefix: prefix.value || undefined,
      delimiter: '/',
      maxKeys: PAGE_SIZE,
      continuationToken: token ?? undefined,
    })
    if (generation !== listGeneration) {
      return
    }

    if (reset) {
      objects.value = page.objects
      folders.value = page.commonPrefixes
      selected.value = []
    } else {
      objects.value = objects.value.concat(page.objects)
      folders.value = Array.from(new Set(folders.value.concat(page.commonPrefixes)))
    }

    nextToken.value = page.isTruncated ? page.nextContinuationToken : null
  } catch (cause) {
    if (generation !== listGeneration) {
      return
    }
    listError.value = errorText(cause)
  } finally {
    if (generation === listGeneration) {
      listLoading.value = false
    }
  }
}

async function loadPolicy(): Promise<void> {
  const generation = ++policyGeneration
  policyLoading.value = true
  policyError.value = ''
  try {
    const result = await api.policy(props.bucket)
    if (generation !== policyGeneration) {
      return
    }
    policyDocument.value = result.document
  } catch (cause) {
    if (generation !== policyGeneration) {
      return
    }
    policyDocument.value = null
    if (!isMissingPolicy(cause)) {
      policyError.value = errorText(cause)
    }
  } finally {
    if (generation === policyGeneration) {
      policyLoading.value = false
    }
  }
}

async function loadLifecycle(): Promise<void> {
  const generation = ++lifecycleGeneration
  lifecycleLoading.value = true
  lifecycleError.value = ''
  try {
    const result = await api.lifecycle(props.bucket)
    if (generation !== lifecycleGeneration) {
      return
    }
    lifecycleRules.value = result.rules
  } catch (cause) {
    if (generation !== lifecycleGeneration) {
      return
    }
    lifecycleRules.value = []
    lifecycleError.value = errorText(cause)
  } finally {
    if (generation === lifecycleGeneration) {
      lifecycleLoading.value = false
    }
  }
}

async function loadVersioning(): Promise<void> {
  const generation = ++versioningGeneration
  versioningLoading.value = true
  versioningError.value = ''
  try {
    const result = await api.versioning(props.bucket)
    if (generation !== versioningGeneration) {
      return
    }
    versioning.value = result
  } catch (cause) {
    if (generation !== versioningGeneration) {
      return
    }
    versioning.value = null
    versioningError.value = errorText(cause)
  } finally {
    if (generation === versioningGeneration) {
      versioningLoading.value = false
    }
  }
}

async function loadGovernance(): Promise<void> {
  await Promise.all([loadPolicy(), loadLifecycle(), loadVersioning()])
}

function resetGovernance(): void {
  policyGeneration += 1
  lifecycleGeneration += 1
  versioningGeneration += 1
  policyDocument.value = null
  policyLoading.value = true
  policyError.value = ''
  lifecycleRules.value = []
  lifecycleLoading.value = true
  lifecycleError.value = ''
  versioning.value = null
  versioningLoading.value = true
  versioningError.value = ''
  policyOpen.value = false
  policyDeleteOpen.value = false
  ruleOpen.value = false
  ruleDeleteOpen.value = false
  ruleDeleteTarget.value = null
}

async function reload(): Promise<void> {
  loading.value = true
  loadError.value = ''
  notFound.value = false
  await Promise.all([loadDetail(), loadObjects(true), loadGovernance()])
  loading.value = false
}

async function refresh(): Promise<void> {
  loadError.value = ''
  await Promise.all([loadDetail(), loadObjects(true), loadGovernance()])
}

function openPrefix(value: string): void {
  if (prefix.value === value) {
    return
  }
  hideDetail()
  prefix.value = value
  objects.value = []
  folders.value = []
  nextToken.value = null
  selected.value = []
  void loadObjects(true)
}

function hideDetail(): void {
  objectGeneration += 1
  detailOpen.value = false
  detailData.value = null
  detailError.value = ''
  detailLoading.value = false
}

async function openDetail(object: ObjectSummary): Promise<void> {
  detailOpen.value = true
  detailKey.value = object.key
  detailData.value = null
  detailError.value = ''
  detailLoading.value = true

  const generation = ++objectGeneration
  try {
    const info = await api.object(props.bucket, object.key)
    if (generation !== objectGeneration) {
      return
    }
    detailData.value = info
  } catch (cause) {
    if (generation !== objectGeneration) {
      return
    }
    detailError.value = errorText(cause)
  } finally {
    if (generation === objectGeneration) {
      detailLoading.value = false
    }
  }
}

function toggleSelectAll(value: boolean | null): void {
  selected.value = value ? objects.value.map((object) => object.key) : []
}

function toggleSelected(key: string, value: boolean): void {
  const next = new Set(selected.value)
  if (value) {
    next.add(key)
  } else {
    next.delete(key)
  }
  selected.value = Array.from(next)
}

async function download(target: ObjectSummary | ObjectDetail): Promise<void> {
  try {
    await downloadObject(props.bucket, target.key)
    Notify.create({ type: 'positive', message: t('bucket.downloadStarted') })
  } catch (cause) {
    Notify.create({ type: 'negative', message: errorText(cause) })
  }
}

function askDelete(target: ObjectSummary | ObjectDetail): void {
  deleteTarget.value = target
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
    await api.deleteObject(props.bucket, target.key)
    deleteOpen.value = false
    if (detailOpen.value && detailKey.value === target.key) {
      hideDetail()
    }
    Notify.create({ type: 'positive', message: t('bucket.deletedOne') })
    await Promise.all([loadObjects(true), loadDetail()])
  } catch (cause) {
    deleteError.value = errorText(cause)
  } finally {
    deleteBusy.value = false
  }
}

function askBatchDelete(): void {
  if (selected.value.length === 0) {
    return
  }
  batchError.value = ''
  batchBusy.value = false
  batchOpen.value = true
}

async function confirmBatchDelete(): Promise<void> {
  const keys = selected.value.slice()
  if (keys.length === 0) {
    return
  }

  batchBusy.value = true
  batchError.value = ''
  try {
    const result = await api.batchDelete(props.bucket, keys)
    batchOpen.value = false
    if (result.errors.length > 0) {
      Notify.create({
        type: 'warning',
        message: t('bucket.deletePartial', { failed: result.errors.length, total: keys.length }),
      })
    } else {
      Notify.create({
        type: 'positive',
        message: t('bucket.deletedMany', { count: result.deleted.length }),
      })
    }
    await Promise.all([loadObjects(true), loadDetail()])
  } catch (cause) {
    batchError.value = errorText(cause)
  } finally {
    batchBusy.value = false
  }
}

function openUpload(): void {
  pickedFile.value = null
  uploadKey.value = ''
  uploadError.value = ''
  progress.value = null
  uploadBusy.value = false
  uploadOpen.value = true
}

function chooseFile(): void {
  fileInput.value?.click()
}

function onFilePicked(event: Event): void {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0] ?? null
  input.value = ''
  pickedFile.value = file
  uploadError.value = ''
  if (file) {
    uploadKey.value = prefix.value + file.name
  }
}

function cancelUpload(): void {
  if (uploadBusy.value) {
    uploadController.value?.abort()
    return
  }
  uploadOpen.value = false
}

async function startUpload(): Promise<void> {
  const file = pickedFile.value
  const key = uploadKey.value.trim()

  if (!file) {
    uploadError.value = t('bucket.uploadEmpty')
    return
  }
  if (!key) {
    uploadError.value = t('bucket.uploadKeyRequired')
    return
  }

  uploadBusy.value = true
  uploadError.value = ''
  progress.value = null

  const controller = new AbortController()
  uploadController.value = controller

  try {
    await uploadObjectFile({
      bucket: props.bucket,
      key,
      file,
      signal: controller.signal,
      onProgress: (value) => {
        progress.value = value
      },
    })
    uploadOpen.value = false
    Notify.create({ type: 'positive', message: t('bucket.uploadDone', { key }) })
    await Promise.all([loadObjects(true), loadDetail()])
  } catch (cause) {
    if (controller.signal.aborted) {
      uploadOpen.value = false
      Notify.create({ type: 'info', message: t('bucket.uploadCanceled') })
    } else {
      uploadError.value = t('bucket.uploadFailed', { message: errorText(cause) })
    }
  } finally {
    uploadBusy.value = false
    uploadController.value = null
  }
}

function openPolicyEditor(): void {
  policyFormError.value = ''
  policyBusy.value = false
  policyDraft.value = policyDocument.value ? prettyJson(policyDocument.value) : starterPolicy()
  policyOpen.value = true
}

async function savePolicy(): Promise<void> {
  const document = policyDraft.value.trim()
  if (!document) {
    policyFormError.value = t('bucket.policyEmpty')
    return
  }

  let parsed: unknown
  try {
    parsed = JSON.parse(document)
  } catch (cause) {
    // Blocked here on purpose: an invalid document never reaches the server.
    policyFormError.value = t('bucket.policyInvalidJson', {
      message: cause instanceof Error ? cause.message : String(cause),
    })
    return
  }

  if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) {
    policyFormError.value = t('bucket.policyInvalidShape')
    return
  }

  policyBusy.value = true
  policyFormError.value = ''
  try {
    const result = await api.putPolicy(props.bucket, document)
    policyDocument.value = result.document
    policyOpen.value = false
    Notify.create({ type: 'positive', message: t('bucket.policySaved') })
    await loadDetail()
  } catch (cause) {
    policyFormError.value = errorText(cause)
  } finally {
    policyBusy.value = false
  }
}

function askDeletePolicy(): void {
  policyDeleteError.value = ''
  policyDeleteBusy.value = false
  policyDeleteOpen.value = true
}

async function confirmDeletePolicy(): Promise<void> {
  policyDeleteBusy.value = true
  policyDeleteError.value = ''
  try {
    await api.deletePolicy(props.bucket)
    policyDocument.value = null
    policyDeleteOpen.value = false
    Notify.create({ type: 'positive', message: t('bucket.policyDeleted') })
    await loadDetail()
  } catch (cause) {
    policyDeleteError.value = errorText(cause)
  } finally {
    policyDeleteBusy.value = false
  }
}

function openNewRule(): void {
  ruleEditingId.value = null
  ruleId.value = ''
  ruleEnabled.value = true
  rulePrefix.value = ''
  ruleDays.value = ''
  ruleFormError.value = ''
  ruleBusy.value = false
  ruleOpen.value = true
}

function openEditRule(rule: LifecycleRule): void {
  ruleEditingId.value = rule.id
  ruleId.value = rule.id
  ruleEnabled.value = rule.enabled
  rulePrefix.value = rule.prefix
  ruleDays.value = rule.expirationDays === null ? '' : String(rule.expirationDays)
  ruleFormError.value = ''
  ruleBusy.value = false
  ruleOpen.value = true
}

function toRuleInput(rule: LifecycleRule): LifecycleRuleInput {
  return {
    id: rule.id,
    enabled: rule.enabled,
    prefix: rule.prefix,
    expirationDays: rule.expirationDays,
    // Keep the stored document as-is for rules the console did not edit.
    document: rule.document,
  }
}

async function saveRule(): Promise<void> {
  const id = ruleId.value.trim()
  if (!id) {
    ruleFormError.value = t('bucket.lifecycleIdRequired')
    return
  }

  const editingId = ruleEditingId.value
  if (lifecycleRules.value.some((rule) => rule.id === id && rule.id !== editingId)) {
    ruleFormError.value = t('bucket.lifecycleIdDuplicate', { id })
    return
  }

  const daysText = ruleDays.value.trim()
  let expirationDays: number | null = null
  if (daysText) {
    const days = Number(daysText)
    if (!/^[1-9]\d*$/.test(daysText) || days > 2147483647) {
      ruleFormError.value = t('bucket.lifecycleDaysInvalid')
      return
    }
    expirationDays = days
  }

  const submitted: LifecycleRuleInput = {
    id,
    enabled: ruleEnabled.value,
    prefix: rulePrefix.value.trim(),
    expirationDays,
  }

  const next = lifecycleRules.value
    .filter((rule) => rule.id !== editingId)
    .map(toRuleInput)
  next.push(submitted)

  ruleBusy.value = true
  ruleFormError.value = ''
  try {
    const result = await api.putLifecycle(props.bucket, next)
    lifecycleRules.value = result.rules
    ruleOpen.value = false
    Notify.create({ type: 'positive', message: t('bucket.lifecycleRuleSaved') })
    await loadDetail()
  } catch (cause) {
    ruleFormError.value = errorText(cause)
  } finally {
    ruleBusy.value = false
  }
}

function askDeleteRule(rule: LifecycleRule): void {
  ruleDeleteTarget.value = rule
  ruleDeleteError.value = ''
  ruleDeleteBusy.value = false
  ruleDeleteOpen.value = true
}

async function confirmDeleteRule(): Promise<void> {
  const target = ruleDeleteTarget.value
  if (!target) {
    return
  }

  ruleDeleteBusy.value = true
  ruleDeleteError.value = ''
  try {
    const next = lifecycleRules.value
      .filter((rule) => rule.id !== target.id)
      .map(toRuleInput)
    const result = await api.putLifecycle(props.bucket, next)
    lifecycleRules.value = result.rules
    ruleDeleteOpen.value = false
    Notify.create({ type: 'positive', message: t('bucket.lifecycleRuleDeleted', { id: target.id }) })
    await loadDetail()
  } catch (cause) {
    ruleDeleteError.value = errorText(cause)
  } finally {
    ruleDeleteBusy.value = false
  }
}

watch(
  () => props.bucket,
  () => {
    prefix.value = ''
    objects.value = []
    folders.value = []
    nextToken.value = null
    detail.value = null
    hideDetail()
    resetGovernance()
    void reload()
  },
)

onMounted(() => {
  void reload()
})

onBeforeUnmount(() => {
  uploadController.value?.abort()
})
</script>

<template>
  <PageHeader :title="detail?.name ?? bucket" :subtitle="t('pages.bucket.subtitle')">
    <template #actions>
      <button type="button" class="btn btn--ghost" @click="navigate({ name: 'buckets' })">
        <AppIcon name="arrowLeft" :size="16" />
        {{ t('bucket.back') }}
      </button>
      <button type="button" class="btn btn--ghost" :disabled="loading || listLoading" @click="refresh">
        <AppIcon name="refresh" :size="16" />
        {{ t('common.refresh') }}
      </button>
      <button v-if="canOperate" type="button" class="btn btn--primary" @click="openUpload">
        <AppIcon name="upload" :size="16" />
        {{ t('bucket.upload') }}
      </button>
    </template>
  </PageHeader>

  <div v-if="loadError" class="error-banner" role="alert">
    <AppIcon name="warning" :size="16" />
    <span>{{ loadError }}</span>
    <button type="button" class="btn btn--sm btn--ghost" @click="refresh">
      {{ t('common.retry') }}
    </button>
  </div>

  <div v-if="loading && !detail" class="panel">
    <div class="state-box">{{ t('common.loading') }}</div>
  </div>

  <div v-else-if="notFound" class="panel">
    <div class="state-box">
      <AppIcon name="bucket" :size="26" />
      <strong>{{ t('bucket.notFoundTitle') }}</strong>
      <p>{{ t('bucket.notFoundBody', { name: bucket }) }}</p>
      <button type="button" class="btn" @click="navigate({ name: 'buckets' })">
        {{ t('bucket.back') }}
      </button>
    </div>
  </div>

  <template v-else>
    <div class="bucket-summary">
      <div class="summary-item panel">
        <span>{{ t('bucket.summaryObjects') }}</span>
        <strong>{{ formatCount(detail?.objectCount) }}</strong>
      </div>
      <div class="summary-item panel">
        <span>{{ t('bucket.summarySize') }}</span>
        <strong>{{ formatBytes(detail?.totalBytes) }}</strong>
      </div>
      <div class="summary-item panel">
        <span>{{ t('bucket.summaryVersioning') }}</span>
        <strong class="summary-versioning">
          <span class="chip" :class="{ 'chip--ok': detail?.versioning === 'enabled' }">
            {{ versioningLabel(detail?.versioning ?? 'off') }}
          </span>
        </strong>
      </div>
      <div class="summary-item panel">
        <span>{{ t('bucket.summaryCreated') }}</span>
        <strong class="summary-date">{{ formatDateTime(detail?.createdAt) }}</strong>
      </div>
    </div>

    <section class="panel browser-panel">
      <div class="browser-head">
        <div class="crumbs">
          <button
            type="button"
            class="crumb-btn"
            :class="{ 'is-current': prefix === '' }"
            @click="openPrefix('')"
          >
            {{ bucket }}
          </button>
          <template v-for="(part, index) in prefixParts" :key="index">
            <AppIcon name="chevronRight" :size="12" class="crumb-sep" />
            <button
              type="button"
              class="crumb-btn"
              :class="{ 'is-current': index === prefixParts.length - 1 }"
              @click="openPrefix(crumbPrefix(index))"
            >
              {{ part }}
            </button>
          </template>
        </div>
        <span class="browser-count">{{ t('common.total', { count: objects.length + folders.length }) }}</span>
      </div>

      <div v-if="selected.length > 0" class="selection-bar">
        <span>{{ t('bucket.selected', { count: selected.length }) }}</span>
        <div class="selection-actions">
          <button
            v-if="canOperate"
            type="button"
            class="btn btn--sm btn--danger"
            @click="askBatchDelete"
          >
            <AppIcon name="trash" :size="14" />
            {{ t('bucket.deleteSelected') }}
          </button>
          <button type="button" class="btn btn--sm btn--ghost" @click="selected = []">
            {{ t('bucket.clearSelection') }}
          </button>
        </div>
      </div>

      <div v-if="listError" class="error-banner browser-error" role="alert">
        <AppIcon name="warning" :size="16" />
        <span>{{ listError }}</span>
        <button type="button" class="btn btn--sm btn--ghost" @click="loadObjects(true)">
          {{ t('common.retry') }}
        </button>
      </div>

      <div
        v-if="listLoading && objects.length === 0 && folders.length === 0"
        class="state-box"
      >
        {{ t('common.loading') }}
      </div>

      <div
        v-else-if="objects.length === 0 && folders.length === 0 && !listError"
        class="state-box"
      >
        <AppIcon name="folder" :size="26" />
        <strong>{{ t('bucket.emptyTitle') }}</strong>
        <p>{{ t('bucket.emptyBody') }}</p>
        <button v-if="canOperate" type="button" class="btn btn--primary" @click="openUpload">
          {{ t('bucket.upload') }}
        </button>
      </div>

      <div v-else-if="objects.length > 0 || folders.length > 0" class="table-scroll">
        <table class="data-table objects-table">
          <thead>
            <tr>
              <th class="select-col">
                <QCheckbox
                  dense
                  :model-value="allSelected"
                  :indeterminate="someSelected && !allSelected"
                  :aria-label="t('bucket.selectAll')"
                  @update:model-value="toggleSelectAll"
                />
              </th>
              <th>{{ t('bucket.columnsName') }}</th>
              <th class="num">{{ t('bucket.columnsSize') }}</th>
              <th>{{ t('bucket.columnsClass') }}</th>
              <th>{{ t('bucket.columnsModified') }}</th>
              <th class="actions-col" />
            </tr>
          </thead>
          <tbody>
            <tr
              v-for="folder in folders"
              :key="folder"
              class="is-clickable"
              @click="openPrefix(folder)"
            >
              <td class="select-col" />
              <td>
                <span class="name-cell">
                  <AppIcon name="folder" :size="16" class="name-icon" />
                  <span>{{ folderName(folder) }}</span>
                </span>
              </td>
              <td class="num muted">—</td>
              <td class="muted">—</td>
              <td class="muted">—</td>
              <td class="actions-col" />
            </tr>
            <tr
              v-for="object in objects"
              :key="object.key"
              class="is-clickable"
              @click="openDetail(object)"
            >
              <td class="select-col" @click.stop>
                <QCheckbox
                  dense
                  :model-value="selectionSet.has(object.key)"
                  :aria-label="object.key"
                  @update:model-value="(value) => toggleSelected(object.key, value === true)"
                />
              </td>
              <td>
                <button type="button" class="link-btn name-cell" @click.stop="openDetail(object)">
                  <AppIcon name="file" :size="16" class="name-icon" />
                  <span>{{ displayName(object.key) }}</span>
                </button>
              </td>
              <td class="num">{{ formatBytes(object.size) }}</td>
              <td>
                <span class="chip">{{ object.storageClass }}</span>
              </td>
              <td class="muted">{{ formatDateTime(object.lastModified) }}</td>
              <td class="actions-col">
                <button
                  type="button"
                  class="icon-action"
                  :title="t('bucket.download')"
                  :aria-label="t('bucket.download')"
                  @click.stop="download(object)"
                >
                  <AppIcon name="download" :size="16" />
                </button>
                <button
                  v-if="canOperate"
                  type="button"
                  class="icon-action icon-action--danger"
                  :title="t('bucket.deleteObject')"
                  :aria-label="t('bucket.deleteObject')"
                  @click.stop="askDelete(object)"
                >
                  <AppIcon name="trash" :size="16" />
                </button>
              </td>
            </tr>
          </tbody>
        </table>
      </div>

      <div v-if="nextToken" class="load-more">
        <button type="button" class="btn btn--ghost" :disabled="listLoading" @click="loadObjects(false)">
          <AppIcon name="chevronDown" :size="15" />
          {{ listLoading ? t('common.loading') : t('bucket.loadMore') }}
        </button>
      </div>
    </section>

    <div class="governance">
      <div class="governance-head">
        <h2>{{ t('bucket.governanceTitle') }}</h2>
        <p class="dialog-note">{{ t('bucket.governanceHint') }}</p>
      </div>

      <div class="governance-grid">
        <article class="panel gov-panel gov-panel--policy">
          <header class="gov-head">
            <div class="gov-heading">
              <AppIcon name="shield" :size="16" class="gov-icon" />
              <div>
                <h3>{{ t('bucket.policyTitle') }}</h3>
                <p class="dialog-note">{{ t('bucket.policyHint') }}</p>
              </div>
            </div>
            <div class="gov-actions">
              <button
                v-if="canOperate"
                type="button"
                class="btn btn--sm btn--ghost"
                :disabled="policyLoading"
                @click="openPolicyEditor"
              >
                {{ policyPresent ? t('common.edit') : t('bucket.policySet') }}
              </button>
              <button
                v-if="canOperate && policyPresent"
                type="button"
                class="btn btn--sm btn--danger"
                @click="askDeletePolicy"
              >
                {{ t('common.delete') }}
              </button>
            </div>
          </header>
          <div class="gov-body">
            <div v-if="policyLoading" class="gov-state">{{ t('common.loading') }}</div>
            <p v-else-if="policyError" class="form-error">
              {{ policyError }}
              <button type="button" class="link-btn gov-retry" @click="loadPolicy()">
                {{ t('common.retry') }}
              </button>
            </p>
            <div v-else-if="!policyPresent" class="gov-state gov-state--empty">
              <AppIcon name="info" :size="18" />
              <span>{{ t('bucket.policyEmptyBody') }}</span>
            </div>
            <pre v-else class="code-block">{{ policyPretty }}</pre>
          </div>
        </article>

        <article class="panel gov-panel gov-panel--lifecycle">
          <header class="gov-head">
            <div class="gov-heading">
              <AppIcon name="pulse" :size="16" class="gov-icon" />
              <div>
                <h3>{{ t('bucket.lifecycleTitle') }}</h3>
                <p class="dialog-note">{{ t('bucket.lifecycleHint') }}</p>
              </div>
            </div>
            <div class="gov-actions">
              <button
                v-if="canOperate"
                type="button"
                class="btn btn--sm btn--ghost"
                :disabled="lifecycleLoading"
                @click="openNewRule"
              >
                <AppIcon name="plus" :size="14" />
                {{ t('bucket.lifecycleAdd') }}
              </button>
            </div>
          </header>
          <div class="gov-body">
            <div v-if="lifecycleLoading" class="gov-state">{{ t('common.loading') }}</div>
            <p v-else-if="lifecycleError" class="form-error">
              {{ lifecycleError }}
              <button type="button" class="link-btn gov-retry" @click="loadLifecycle()">
                {{ t('common.retry') }}
              </button>
            </p>
            <div v-else-if="lifecycleRules.length === 0" class="gov-state gov-state--empty">
              <AppIcon name="info" :size="18" />
              <span>{{ t('bucket.lifecycleEmpty') }}</span>
            </div>
            <div v-else class="table-scroll">
              <table class="data-table gov-table">
                <thead>
                  <tr>
                    <th>{{ t('bucket.lifecycleColumnsId') }}</th>
                    <th>{{ t('bucket.lifecycleColumnsPrefix') }}</th>
                    <th>{{ t('bucket.lifecycleColumnsExpiration') }}</th>
                    <th>{{ t('bucket.lifecycleColumnsStatus') }}</th>
                    <th v-if="canOperate" class="actions-col" />
                  </tr>
                </thead>
                <tbody>
                  <tr v-for="rule in lifecycleRules" :key="rule.id">
                    <td class="mono">{{ rule.id }}</td>
                    <td class="mono">{{ rule.prefix || '—' }}</td>
                    <td>
                      {{
                        rule.expirationDays === null
                          ? t('bucket.lifecycleNoExpiration')
                          : t('bucket.lifecycleDays', { days: rule.expirationDays })
                      }}
                    </td>
                    <td>
                      <span class="chip" :class="{ 'chip--ok': rule.enabled }">
                        {{ rule.enabled ? t('bucket.lifecycleEnabled') : t('bucket.lifecycleDisabled') }}
                      </span>
                    </td>
                    <td v-if="canOperate" class="actions-col">
                      <button type="button" class="link-btn gov-row-action" @click="openEditRule(rule)">
                        {{ t('common.edit') }}
                      </button>
                      <button
                        type="button"
                        class="link-btn gov-row-action gov-row-action--danger"
                        @click="askDeleteRule(rule)"
                      >
                        {{ t('common.delete') }}
                      </button>
                    </td>
                  </tr>
                </tbody>
              </table>
            </div>
          </div>
        </article>

        <article class="panel gov-panel gov-panel--versioning">
          <header class="gov-head">
            <div class="gov-heading">
              <AppIcon name="info" :size="16" class="gov-icon" />
              <div>
                <h3>{{ t('bucket.versioningTitle') }}</h3>
                <p class="dialog-note">{{ t('bucket.versioningHint') }}</p>
              </div>
            </div>
            <span
              v-if="versioning"
              class="chip"
              :class="{ 'chip--ok': versioning.status === 'enabled' }"
            >
              {{ versioningLabel(versioning.status) }}
            </span>
          </header>
          <div class="gov-body">
            <div v-if="versioningLoading" class="gov-state">{{ t('common.loading') }}</div>
            <p v-else-if="versioningError" class="form-error">
              {{ versioningError }}
              <button type="button" class="link-btn gov-retry" @click="loadVersioning()">
                {{ t('common.retry') }}
              </button>
            </p>
            <template v-else-if="versioning">
              <dl class="gov-facts">
                <div>
                  <dt>{{ t('bucket.versioningState') }}</dt>
                  <dd>{{ versioningLabel(versioning.status) }}</dd>
                </div>
                <div>
                  <dt>{{ t('bucket.versioningApplies') }}</dt>
                  <dd>{{ versioning.dataPlaneApplies ? t('common.yes') : t('common.no') }}</dd>
                </div>
              </dl>
              <p v-if="!versioning.dataPlaneApplies" class="gov-note">
                <AppIcon name="warning" :size="15" />
                <span>{{ t('bucket.versioningInert') }}</span>
              </p>
            </template>
          </div>
        </article>
      </div>
    </div>
  </template>

  <QDialog v-model="detailOpen" @hide="hideDetail">
    <div class="dialog-card dialog-card--wide">
      <div class="dialog-card__head">
        <h2>{{ t('bucket.detailTitle') }}</h2>
        <button
          type="button"
          class="icon-action"
          :aria-label="t('common.close')"
          @click="detailOpen = false"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>

      <div class="dialog-card__body">
        <div v-if="detailLoading" class="state-box">{{ t('bucket.detailLoading') }}</div>
        <p v-else-if="detailError" class="form-error">{{ detailError }}</p>
        <template v-else-if="detailData">
          <div class="detail-key">{{ detailData.key }}</div>

          <dl class="detail-grid">
            <div>
              <dt>{{ t('bucket.fieldSize') }}</dt>
              <dd>{{ formatBytes(detailData.size) }}</dd>
            </div>
            <div>
              <dt>{{ t('bucket.fieldEtag') }}</dt>
              <dd class="mono">{{ valueOrDash(detailData.etag) }}</dd>
            </div>
            <div>
              <dt>{{ t('bucket.fieldClass') }}</dt>
              <dd>{{ valueOrDash(detailData.storageClass) }}</dd>
            </div>
            <div>
              <dt>{{ t('bucket.fieldContentType') }}</dt>
              <dd>{{ valueOrDash(detailData.contentType) }}</dd>
            </div>
            <div>
              <dt>{{ t('bucket.fieldModified') }}</dt>
              <dd>{{ formatDateTime(detailData.lastModified) }}</dd>
            </div>
            <div>
              <dt>{{ t('bucket.fieldVersionId') }}</dt>
              <dd class="mono">{{ valueOrDash(detailData.versionId) }}</dd>
            </div>
            <div>
              <dt>{{ t('bucket.fieldLatest') }}</dt>
              <dd>{{ detailData.isLatest ? t('common.yes') : t('common.no') }}</dd>
            </div>
            <div>
              <dt>{{ t('bucket.fieldDeleteMarker') }}</dt>
              <dd>
                <span v-if="detailData.isDeleteMarker" class="chip chip--warn">
                  {{ t('common.yes') }}
                </span>
                <span v-else>{{ t('common.no') }}</span>
              </dd>
            </div>
            <div>
              <dt>{{ t('bucket.fieldOwner') }}</dt>
              <dd>{{ valueOrDash(detailData.ownerId) }}</dd>
            </div>
            <div>
              <dt>{{ t('bucket.fieldBlobPath') }}</dt>
              <dd class="mono">{{ valueOrDash(detailData.blobPath) }}</dd>
            </div>
          </dl>

          <div>
            <h3 class="detail-subtitle">{{ t('bucket.metadataTitle') }}</h3>
            <p v-if="metadataEntries.length === 0" class="dialog-note">
              {{ t('bucket.metadataEmpty') }}
            </p>
            <table v-else class="metadata-table">
              <tbody>
                <tr v-for="[name, value] in metadataEntries" :key="name">
                  <th>{{ name }}</th>
                  <td>{{ value }}</td>
                </tr>
              </tbody>
            </table>
          </div>
        </template>
      </div>

      <div class="dialog-card__foot">
        <button type="button" class="btn btn--ghost" @click="detailOpen = false">
          {{ t('common.close') }}
        </button>
        <button
          v-if="detailData && canOperate"
          type="button"
          class="btn btn--danger"
          @click="askDelete(detailData)"
        >
          <AppIcon name="trash" :size="15" />
          {{ t('bucket.deleteObject') }}
        </button>
        <button v-if="detailData" type="button" class="btn btn--primary" @click="download(detailData)">
          <AppIcon name="download" :size="15" />
          {{ t('bucket.download') }}
        </button>
      </div>
    </div>
  </QDialog>

  <QDialog v-model="deleteOpen">
    <form class="dialog-card" @submit.prevent="confirmDelete">
      <div class="dialog-card__head">
        <h2>{{ t('bucket.deleteTitle') }}</h2>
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
        <p class="dialog-note">{{ t('bucket.deleteBody', { key: deleteTarget?.key ?? '' }) }}</p>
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

  <QDialog v-model="batchOpen">
    <form class="dialog-card" @submit.prevent="confirmBatchDelete">
      <div class="dialog-card__head">
        <h2>{{ t('bucket.batchDeleteTitle', { count: selected.length }) }}</h2>
        <button
          type="button"
          class="icon-action"
          :aria-label="t('common.close')"
          @click="batchOpen = false"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>
      <div class="dialog-card__body">
        <p class="dialog-note">{{ t('bucket.batchDeleteBody') }}</p>
        <p v-if="batchError" class="form-error">{{ batchError }}</p>
      </div>
      <div class="dialog-card__foot">
        <button type="button" class="btn btn--ghost" @click="batchOpen = false">
          {{ t('common.cancel') }}
        </button>
        <button type="submit" class="btn btn--danger" :disabled="batchBusy">
          {{ batchBusy ? t('common.loading') : t('bucket.deleteSelected') }}
        </button>
      </div>
    </form>
  </QDialog>

  <QDialog v-model="uploadOpen" :persistent="uploadBusy">
    <form class="dialog-card" @submit.prevent="startUpload">
      <div class="dialog-card__head">
        <h2>{{ t('bucket.uploadTitle') }}</h2>
        <button
          type="button"
          class="icon-action"
          :aria-label="t('common.close')"
          :disabled="uploadBusy"
          @click="uploadOpen = false"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>
      <div class="dialog-card__body">
        <input ref="fileInput" type="file" class="hidden-input" @change="onFilePicked" />

        <div class="file-row">
          <button
            type="button"
            class="btn btn--ghost btn--sm"
            :disabled="uploadBusy"
            @click="chooseFile"
          >
            <AppIcon name="upload" :size="14" />
            {{ t('bucket.uploadChoose') }}
          </button>
          <span v-if="pickedFile" class="file-name">{{ pickedFile.name }}</span>
          <span v-else class="dialog-note">{{ t('bucket.uploadEmpty') }}</span>
          <span v-if="pickedFile" class="file-size">{{ formatBytes(pickedFile.size) }}</span>
        </div>

        <QInput
          v-model="uploadKey"
          outlined
          dense
          :disable="uploadBusy"
          :label="t('bucket.uploadKey')"
          :hint="t('bucket.uploadLimit')"
        />

        <div v-if="uploadBusy || progress" class="progress-wrap">
          <div class="progress-track">
            <div class="progress-track__bar" :style="{ width: uploadPercent + '%' }" />
          </div>
          <span class="progress-meta">{{ uploadStatus }}</span>
        </div>

        <p v-if="uploadError" class="form-error">{{ uploadError }}</p>
      </div>
      <div class="dialog-card__foot">
        <button type="button" class="btn btn--ghost" @click="cancelUpload">
          {{ t('common.cancel') }}
        </button>
        <button type="submit" class="btn btn--primary" :disabled="uploadBusy || !pickedFile">
          {{ uploadBusy ? t('bucket.uploadBusy') : t('bucket.upload') }}
        </button>
      </div>
    </form>
  </QDialog>

  <QDialog v-model="policyOpen" :persistent="policyBusy">
    <form class="dialog-card dialog-card--wide" @submit.prevent="savePolicy">
      <div class="dialog-card__head">
        <h2>{{ t('bucket.policyEditTitle') }}</h2>
        <button
          type="button"
          class="icon-action"
          :aria-label="t('common.close')"
          :disabled="policyBusy"
          @click="policyOpen = false"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>
      <div class="dialog-card__body">
        <p class="dialog-note">{{ t('bucket.policyEditHint') }}</p>
        <textarea
          v-model="policyDraft"
          class="code-editor"
          spellcheck="false"
          :aria-label="t('bucket.policyTitle')"
          :disabled="policyBusy"
        />
        <p v-if="policyFormError" class="form-error">{{ policyFormError }}</p>
      </div>
      <div class="dialog-card__foot">
        <button type="button" class="btn btn--ghost" :disabled="policyBusy" @click="policyOpen = false">
          {{ t('common.cancel') }}
        </button>
        <button type="submit" class="btn btn--primary" :disabled="policyBusy">
          {{ policyBusy ? t('common.loading') : t('common.save') }}
        </button>
      </div>
    </form>
  </QDialog>

  <QDialog v-model="policyDeleteOpen">
    <form class="dialog-card" @submit.prevent="confirmDeletePolicy">
      <div class="dialog-card__head">
        <h2>{{ t('bucket.policyDeleteTitle') }}</h2>
        <button
          type="button"
          class="icon-action"
          :aria-label="t('common.close')"
          @click="policyDeleteOpen = false"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>
      <div class="dialog-card__body">
        <p class="dialog-note">{{ t('bucket.policyDeleteBody', { bucket }) }}</p>
        <p v-if="policyDeleteError" class="form-error">{{ policyDeleteError }}</p>
      </div>
      <div class="dialog-card__foot">
        <button type="button" class="btn btn--ghost" @click="policyDeleteOpen = false">
          {{ t('common.cancel') }}
        </button>
        <button type="submit" class="btn btn--danger" :disabled="policyDeleteBusy">
          {{ policyDeleteBusy ? t('common.loading') : t('common.delete') }}
        </button>
      </div>
    </form>
  </QDialog>

  <QDialog v-model="ruleOpen" :persistent="ruleBusy">
    <form class="dialog-card" @submit.prevent="saveRule">
      <div class="dialog-card__head">
        <h2>{{ ruleEditingId === null ? t('bucket.lifecycleCreateTitle') : t('bucket.lifecycleEditTitle') }}</h2>
        <button
          type="button"
          class="icon-action"
          :aria-label="t('common.close')"
          :disabled="ruleBusy"
          @click="ruleOpen = false"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>
      <div class="dialog-card__body">
        <QInput
          v-model="ruleId"
          outlined
          dense
          autofocus
          :disable="ruleBusy"
          :label="t('bucket.lifecycleId')"
          :hint="t('bucket.lifecycleIdHint')"
        />
        <QInput
          v-model="rulePrefix"
          outlined
          dense
          :disable="ruleBusy"
          :label="t('bucket.lifecyclePrefix')"
        />
        <QInput
          v-model="ruleDays"
          outlined
          dense
          type="number"
          :disable="ruleBusy"
          :label="t('bucket.lifecycleExpiration')"
          :hint="t('bucket.lifecycleExpirationHint')"
        />
        <QCheckbox v-model="ruleEnabled" :disable="ruleBusy" :label="t('bucket.lifecycleEnabledLabel')" />
        <p v-if="ruleFormError" class="form-error">{{ ruleFormError }}</p>
      </div>
      <div class="dialog-card__foot">
        <button type="button" class="btn btn--ghost" :disabled="ruleBusy" @click="ruleOpen = false">
          {{ t('common.cancel') }}
        </button>
        <button type="submit" class="btn btn--primary" :disabled="ruleBusy">
          {{ ruleBusy ? t('common.loading') : t('common.save') }}
        </button>
      </div>
    </form>
  </QDialog>

  <QDialog v-model="ruleDeleteOpen">
    <form class="dialog-card" @submit.prevent="confirmDeleteRule">
      <div class="dialog-card__head">
        <h2>{{ t('bucket.lifecycleDeleteTitle') }}</h2>
        <button
          type="button"
          class="icon-action"
          :aria-label="t('common.close')"
          @click="ruleDeleteOpen = false"
        >
          <AppIcon name="close" :size="16" />
        </button>
      </div>
      <div class="dialog-card__body">
        <p class="dialog-note">{{ t('bucket.lifecycleDeleteBody', { id: ruleDeleteTarget?.id ?? '' }) }}</p>
        <p v-if="ruleDeleteError" class="form-error">{{ ruleDeleteError }}</p>
      </div>
      <div class="dialog-card__foot">
        <button type="button" class="btn btn--ghost" @click="ruleDeleteOpen = false">
          {{ t('common.cancel') }}
        </button>
        <button type="submit" class="btn btn--danger" :disabled="ruleDeleteBusy">
          {{ ruleDeleteBusy ? t('common.loading') : t('common.delete') }}
        </button>
      </div>
    </form>
  </QDialog>
</template>

<style scoped>
.bucket-summary {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(160px, 1fr));
  gap: 12px;
  margin-bottom: 16px;
}

.summary-item {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 12px 14px;
}

.summary-item span {
  color: var(--s3-muted);
  font-size: 11px;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
}

.summary-item strong {
  font-size: 17px;
  font-weight: 640;
}

.summary-item .summary-versioning {
  font-weight: 400;
}

.summary-item .summary-date {
  font-size: 13px;
  font-weight: 550;
  white-space: nowrap;
}

.browser-panel {
  overflow: hidden;
}

.browser-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  flex-wrap: wrap;
  padding: 10px 14px;
  border-bottom: 1px solid var(--s3-border);
}

.crumbs {
  display: flex;
  align-items: center;
  gap: 4px;
  flex-wrap: wrap;
  min-width: 0;
}

.crumb-btn {
  padding: 2px 6px;
  border: none;
  border-radius: 6px;
  background: transparent;
  color: var(--s3-muted-strong);
  font: inherit;
  font-size: 12.5px;
  cursor: pointer;
  white-space: nowrap;
}

.crumb-btn:hover {
  background: var(--s3-hover);
  color: var(--s3-text);
}

.crumb-btn.is-current {
  color: var(--s3-text);
  font-weight: 600;
}

.crumb-sep {
  color: var(--s3-muted);
}

.browser-count {
  margin-left: auto;
  color: var(--s3-muted);
  font-size: 12.5px;
}

.selection-bar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  flex-wrap: wrap;
  padding: 9px 14px;
  border-bottom: 1px solid var(--s3-primary-border);
  background: var(--s3-primary-soft);
  color: var(--s3-primary);
  font-size: 12.5px;
  font-weight: 550;
}

.selection-actions {
  display: flex;
  gap: 8px;
}

.browser-error {
  margin: 12px 14px;
}

.objects-table .select-col {
  width: 38px;
  padding: 6px 0 6px 14px;
}

.name-cell {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  word-break: break-all;
}

.name-icon {
  color: var(--s3-muted);
}

.muted {
  color: var(--s3-muted);
  white-space: nowrap;
}

.load-more {
  display: flex;
  justify-content: center;
  padding: 12px 14px;
  border-top: 1px solid var(--s3-border);
}

.detail-key {
  padding: 9px 11px;
  border: 1px solid var(--s3-border);
  border-radius: 8px;
  background: var(--s3-panel-2);
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
  font-size: 12.5px;
  word-break: break-all;
}

.detail-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
  gap: 13px 20px;
  margin: 0;
}

.detail-grid dt {
  color: var(--s3-muted);
  font-size: 11px;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
}

.detail-grid dd {
  margin: 3px 0 0;
  font-size: 13px;
  word-break: break-all;
}

.mono {
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
  font-size: 12px;
}

.detail-subtitle {
  margin: 0 0 8px;
  color: var(--s3-text);
  font-size: 13px;
  font-weight: 620;
}

.metadata-table {
  width: 100%;
  border-collapse: collapse;
  font-size: 12.5px;
}

.metadata-table th,
.metadata-table td {
  padding: 7px 10px;
  border-bottom: 1px solid var(--s3-border);
  text-align: left;
  vertical-align: top;
  word-break: break-all;
}

.metadata-table tr:last-child th,
.metadata-table tr:last-child td {
  border-bottom: none;
}

.metadata-table th {
  width: 32%;
  color: var(--s3-muted);
  font-weight: 600;
}

.hidden-input {
  display: none;
}

.file-row {
  display: flex;
  align-items: center;
  gap: 10px;
  flex-wrap: wrap;
  padding: 10px 12px;
  border: 1px dashed var(--s3-border-strong);
  border-radius: 9px;
  background: var(--s3-panel-2);
}

.file-name {
  font-size: 13px;
  font-weight: 550;
  word-break: break-all;
}

.file-size {
  margin-left: auto;
  color: var(--s3-muted);
  font-size: 12px;
  white-space: nowrap;
}

.progress-wrap {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.progress-meta {
  color: var(--s3-muted);
  font-size: 12px;
}

.governance {
  margin-top: 22px;
}

.governance-head {
  margin-bottom: 12px;
}

.governance-head h2 {
  margin: 0 0 2px;
  font-size: 15px;
  font-weight: 640;
}

.governance-grid {
  display: grid;
  grid-template-columns: minmax(0, 1.65fr) minmax(0, 1fr);
  gap: 14px;
  align-items: start;
}

.gov-panel--policy {
  grid-column: 1;
  grid-row: 1;
}

.gov-panel--versioning {
  grid-column: 2;
  grid-row: 1;
}

.gov-panel--lifecycle {
  grid-column: 1 / -1;
  grid-row: 2;
}

@media (max-width: 1000px) {
  .governance-grid {
    grid-template-columns: minmax(0, 1fr);
  }

  .gov-panel--policy,
  .gov-panel--versioning,
  .gov-panel--lifecycle {
    grid-column: 1;
    grid-row: auto;
  }
}

.gov-panel {
  display: flex;
  flex-direction: column;
  overflow: hidden;
}

.gov-head {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 12px;
  padding: 13px 15px;
  border-bottom: 1px solid var(--s3-border);
}

.gov-heading {
  display: flex;
  gap: 10px;
  min-width: 0;
}

.gov-icon {
  flex: none;
  margin-top: 2px;
  color: var(--s3-muted);
}

.gov-heading h3 {
  margin: 0;
  font-size: 13.5px;
  font-weight: 620;
}

.gov-heading .dialog-note {
  margin-top: 2px;
}

.gov-actions {
  display: flex;
  flex: none;
  gap: 8px;
}

.gov-body {
  display: flex;
  flex-direction: column;
  gap: 10px;
  min-width: 0;
  padding: 14px 15px;
}

.gov-state {
  color: var(--s3-muted);
  font-size: 12.5px;
}

.gov-state--empty {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 0;
}

.gov-retry {
  margin-left: 6px;
  color: var(--s3-primary);
  font-size: 12px;
}

.code-block {
  margin: 0;
  padding: 12px 13px;
  max-height: 280px;
  border: 1px solid var(--s3-border);
  border-radius: 9px;
  background: var(--s3-panel-2);
  color: var(--s3-text);
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
  font-size: 12px;
  line-height: 1.55;
  overflow: auto;
}

.code-editor {
  width: 100%;
  min-height: 320px;
  padding: 12px 13px;
  border: 1px solid var(--s3-border-strong);
  border-radius: 9px;
  background: var(--s3-panel-2);
  color: var(--s3-text);
  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
  font-size: 12.5px;
  line-height: 1.55;
  resize: vertical;
}

.code-editor:focus {
  outline: none;
  border-color: var(--s3-primary);
}

.gov-table thead th {
  padding: 8px 10px;
}

.gov-table tbody td {
  padding: 9px 10px;
}

.gov-table thead th:first-child,
.gov-table tbody td:first-child {
  padding-left: 0;
}

.gov-row-action {
  font-size: 12px;
  font-weight: 500;
}

.gov-row-action + .gov-row-action {
  margin-left: 10px;
}

.gov-row-action--danger {
  color: var(--s3-danger);
}

.gov-facts {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 10px;
  margin: 0;
}

.gov-facts dt {
  color: var(--s3-muted);
  font-size: 11px;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
}

.gov-facts dd {
  margin: 3px 0 0;
  font-size: 13px;
}

.gov-note {
  display: flex;
  gap: 8px;
  margin: 0;
  padding: 9px 11px;
  border: 1px solid var(--s3-warning-border);
  border-radius: 8px;
  background: var(--s3-warning-soft);
  color: var(--s3-warning);
  font-size: 12px;
}

.gov-note svg {
  flex: none;
  margin-top: 1px;
}
</style>

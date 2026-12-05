import type { ConsoleRole } from './roles'

export class ApiError extends Error {
  constructor(
    readonly code: string,
    message: string,
    readonly status: number,
  ) {
    super(message)
    this.name = 'ApiError'
  }
}

export type QueryValue = string | number | boolean | null | undefined
export type Query = Record<string, QueryValue>

export interface SessionInfo {
  name: string
  role: ConsoleRole
  authSource: string
  csrfToken: string
}

export interface LoginResult {
  name: string
  role: ConsoleRole
}

export interface Overview {
  bucketCount: number
  objectCount: number
  totalBytes: number
  version: string
}

export interface BucketSummary {
  name: string
  createdAt: string
  versioning: string
  objectLockEnabled: boolean
  objectCount: number
  totalBytes: number
}

export interface BucketDetail extends BucketSummary {
  policyPresent: boolean
  lifecycleRuleCount: number
}

export interface ObjectSummary {
  key: string
  size: number
  etag: string
  lastModified: string
  storageClass: string
}

export interface ObjectList {
  objects: ObjectSummary[]
  commonPrefixes: string[]
  isTruncated: boolean
  nextContinuationToken: string | null
}

export interface ObjectDetail extends ObjectSummary {
  versionId: string | null
  isLatest: boolean
  isDeleteMarker: boolean
  contentType: string | null
  metadata: Record<string, string>
  ownerId: string | null
  blobPath: string | null
}

export interface BatchDeleteResult {
  deleted: string[]
  errors: { key: string; code: string }[]
}

export interface BucketPolicy {
  document: string
}

export interface LifecycleRule {
  id: string
  enabled: boolean
  prefix: string
  expirationDays: number | null
  document: string
}

export interface LifecycleConfig {
  rules: LifecycleRule[]
}

/** A rule as the console submits it; the server stores the submitted JSON. */
export interface LifecycleRuleInput {
  id: string
  enabled: boolean
  prefix: string
  expirationDays: number | null
  /** Keeps an existing rule document; omitted when the fields should rebuild it. */
  document?: string
}

export interface VersioningInfo {
  status: string
  dataPlaneApplies: boolean
}

export interface AccessKey {
  accessKeyId: string
  description: string | null
  status: string
  isRoot: boolean
  createdAt: string
  expiresAt: string | null
}

export interface AccessKeySecret extends AccessKey {
  secretAccessKey: string
}

export interface PresignResult {
  method: string
  url: string
  expiresSeconds: number
  contentType: string | null
}

export interface MultipartUpload {
  uploadId: string
}

export interface HealthCheck {
  name: string
  status: string
  detail: string
}

export interface HealthReport {
  status: string
  generatedAt: string
  version: string
  checks: HealthCheck[]
}

export interface AdminUiSettings {
  path: string
  embedded: boolean
}

export interface ConsoleSettings {
  path: string
  sessionHours: number
  loginMaxAttempts: number
  loginLockoutSeconds: number
  publicOrigin: string | null
}

export interface SettingsReport {
  version: string
  generatedAt: string
  adminUi: AdminUiSettings
  console: ConsoleSettings
  reservedPathPrefixes: string[]
}

export interface AuditEvent {
  id: number
  occurredAt: string
  actor: string | null
  action: string
  bucket: string | null
  key: string | null
  statusCode: number | null
  remoteAddress: string | null
  detailJson: string | null
}

export interface AuditPage {
  events: AuditEvent[]
  nextBeforeMs: number | null
  nextBeforeId: number | null
  hasMore: boolean
}

export interface AuditVerify {
  status: string
  checkedEvents: number
  invalidEvents: number
  oldestId: number | null
  newestId: number | null
  oldestAt: string | null
  newestAt: string | null
  truncated: boolean
  note: string
}

const API_BASE = (() => {
  const meta = document
    .querySelector('meta[name="s3sharp-api-base"]')
    ?.getAttribute('content')
    ?.trim()
  const configured = meta || '/api/console'
  return configured.replace(/\/+$/, '')
})()

function readCookie(name: string): string {
  const prefix = name + '='
  for (const part of document.cookie.split(';')) {
    const entry = part.trim()
    if (entry.startsWith(prefix)) {
      return decodeURIComponent(entry.slice(prefix.length))
    }
  }
  return ''
}

function buildUrl(path: string, query?: Query): string {
  const url = API_BASE + (path.startsWith('/') ? path : `/${path}`)
  if (!query) {
    return url
  }
  const params = new URLSearchParams()
  for (const [key, value] of Object.entries(query)) {
    if (value !== null && value !== undefined && value !== '') {
      params.set(key, String(value))
    }
  }
  const search = params.toString()
  return search ? `${url}?${search}` : url
}

interface RequestOptions {
  method?: 'GET' | 'POST' | 'PUT' | 'DELETE' | 'HEAD'
  body?: unknown
  query?: Query
}

async function request<T>(path: string, options: RequestOptions = {}): Promise<T> {
  const method = options.method ?? 'GET'
  const headers: Record<string, string> = { Accept: 'application/json' }

  if (options.body !== undefined) {
    headers['Content-Type'] = 'application/json'
  }
  if (method !== 'GET' && method !== 'HEAD') {
    const csrf = readCookie('s3sharp-console-csrf')
    if (csrf) {
      headers['X-S3Sharp-CSRF'] = csrf
    }
  }

  let response: Response
  try {
    response = await fetch(buildUrl(path, options.query), {
      method,
      headers,
      credentials: 'same-origin',
      body: options.body === undefined ? undefined : JSON.stringify(options.body),
    })
  } catch (cause) {
    throw new ApiError(
      'network_error',
      cause instanceof Error ? cause.message : 'network request failed',
      0,
    )
  }

  if (response.status === 401) {
    window.dispatchEvent(new CustomEvent('s3sharp:unauthorized'))
  }

  const text = await response.text()
  let payload: unknown = null
  if (text) {
    try {
      payload = JSON.parse(text)
    } catch {
      payload = text
    }
  }

  if (!response.ok) {
    const detail = payload as Partial<{ code: string; message: string }> | null
    throw new ApiError(
      typeof detail?.code === 'string' ? detail.code : `http_${response.status}`,
      typeof detail?.message === 'string'
        ? detail.message
        : response.statusText || `HTTP ${response.status}`,
      response.status,
    )
  }

  return payload as T
}

const enc = encodeURIComponent

export const api = {
  session: () => request<SessionInfo>('/session'),

  login: (userName: string, password: string) =>
    request<LoginResult>('/auth/login', { method: 'POST', body: { userName, password } }),

  logout: () => request<void>('/auth/logout', { method: 'POST', body: {} }),

  overview: () => request<Overview>('/overview'),

  buckets: () => request<BucketSummary[]>('/buckets'),

  bucket: (bucket: string) => request<BucketDetail>(`/buckets/${enc(bucket)}`),

  createBucket: (name: string) => request<BucketDetail>('/buckets', { method: 'POST', body: { name } }),

  deleteBucket: (bucket: string, force = false) =>
    request<void>(`/buckets/${enc(bucket)}`, { method: 'DELETE', query: { force } }),

  objects: (
    bucket: string,
    params: { prefix?: string; delimiter?: string; maxKeys?: number; continuationToken?: string } = {},
  ) => request<ObjectList>(`/buckets/${enc(bucket)}/objects`, { query: params }),

  object: (bucket: string, key: string, versionId?: string) =>
    request<ObjectDetail>(`/buckets/${enc(bucket)}/objects/detail`, {
      query: { key, versionId },
    }),

  deleteObject: (bucket: string, key: string, versionId?: string) =>
    request<void>(`/buckets/${enc(bucket)}/object`, {
      method: 'DELETE',
      query: { key, versionId },
    }),

  batchDelete: (bucket: string, keys: string[]) =>
    request<BatchDeleteResult>(`/buckets/${enc(bucket)}/objects/batch-delete`, {
      method: 'POST',
      body: { keys },
    }),

  policy: (bucket: string) => request<BucketPolicy>(`/buckets/${enc(bucket)}/policy`),

  putPolicy: (bucket: string, document: string) =>
    request<BucketPolicy>(`/buckets/${enc(bucket)}/policy`, {
      method: 'PUT',
      body: { document },
    }),

  deletePolicy: (bucket: string) =>
    request<void>(`/buckets/${enc(bucket)}/policy`, { method: 'DELETE' }),

  lifecycle: (bucket: string) => request<LifecycleConfig>(`/buckets/${enc(bucket)}/lifecycle`),

  putLifecycle: (bucket: string, rules: LifecycleRuleInput[]) =>
    request<LifecycleConfig>(`/buckets/${enc(bucket)}/lifecycle`, {
      method: 'PUT',
      body: { rules },
    }),

  deleteLifecycle: (bucket: string) =>
    request<void>(`/buckets/${enc(bucket)}/lifecycle`, { method: 'DELETE' }),

  versioning: (bucket: string) =>
    request<VersioningInfo>(`/buckets/${enc(bucket)}/versioning`),

  accessKeys: () => request<AccessKey[]>('/access-keys'),

  createAccessKey: (description?: string, expiresAt?: string) =>
    request<AccessKeySecret>('/access-keys', {
      method: 'POST',
      body: { description: description || null, expiresAt: expiresAt || null },
    }),

  deleteAccessKey: (id: string) =>
    request<void>(`/access-keys/${enc(id)}`, { method: 'DELETE' }),

  rotateAccessKey: (id: string) =>
    request<AccessKeySecret>(`/access-keys/${enc(id)}/rotate`, { method: 'POST', body: {} }),

  presignUpload: (bucket: string, key: string, contentType?: string, expiresSeconds?: number) =>
    request<PresignResult>(`/buckets/${enc(bucket)}/objects/presign-upload`, {
      method: 'POST',
      body: { key, contentType: contentType || null, expiresSeconds: expiresSeconds || null },
    }),

  presignDownload: (bucket: string, key: string, expiresSeconds?: number) =>
    request<PresignResult>(`/buckets/${enc(bucket)}/objects/presign-download`, {
      method: 'POST',
      body: { key, expiresSeconds: expiresSeconds || null },
    }),

  createMultipart: (bucket: string, key: string, contentType?: string) =>
    request<MultipartUpload>(`/buckets/${enc(bucket)}/multipart`, {
      method: 'POST',
      body: { key, contentType: contentType || null },
    }),

  presignPart: (bucket: string, uploadId: string, partNumber: number) =>
    request<PresignResult>(
      `/buckets/${enc(bucket)}/multipart/${enc(uploadId)}/parts/${partNumber}/presign`,
      { method: 'POST', body: {} },
    ),

  completeMultipart: (bucket: string, uploadId: string, parts: { partNumber: number; etag: string }[]) =>
    request<void>(`/buckets/${enc(bucket)}/multipart/${enc(uploadId)}/complete`, {
      method: 'POST',
      body: { parts },
    }),

  abortMultipart: (bucket: string, uploadId: string) =>
    request<void>(`/buckets/${enc(bucket)}/multipart/${enc(uploadId)}`, { method: 'DELETE' }),

  health: () => request<HealthReport>('/health'),

  settingsReport: () => request<SettingsReport>('/settings'),

  audit: (params: { limit?: number; beforeMs?: number; beforeId?: number } = {}) =>
    request<AuditPage>('/audit', { query: params }),

  verifyAudit: () => request<AuditVerify>('/audit/verify'),
}

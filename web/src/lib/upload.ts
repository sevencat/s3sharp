import { api } from './api'

/** Files above this size go through the multipart path. */
export const SINGLE_PUT_LIMIT = 5 * 1024 * 1024

/** S3 requires every part but the last to be at least 5 MiB. */
export const PART_SIZE = 8 * 1024 * 1024

export interface UploadProgress {
  loaded: number
  total: number
  part: number
  parts: number
  phase: 'single' | 'multipart'
}

export interface UploadOptions {
  bucket: string
  key: string
  file: File
  onProgress?: (progress: UploadProgress) => void
  signal?: AbortSignal
}

async function putPresigned(
  url: string,
  body: Blob,
  contentType: string | null,
  signal?: AbortSignal,
): Promise<string | null> {
  const headers: Record<string, string> = {}
  if (contentType) {
    headers['Content-Type'] = contentType
  }

  const response = await fetch(url, { method: 'PUT', body, headers, signal })
  if (!response.ok) {
    const detail = await response.text().catch(() => '')
    throw new Error(detail.trim() || `Upload failed with HTTP ${response.status}`)
  }

  return response.headers.get('ETag')
}

/**
 * Uploads one object through the console's presigned-transfer API. Small files
 * use a single presigned PUT; larger files are split into 8 MiB parts, each
 * signed and sent on its own, then committed and aborted on failure so a
 * half-finished upload never lingers in the bucket.
 */
export async function uploadFile(options: UploadOptions): Promise<void> {
  const { bucket, key, file, onProgress, signal } = options

  if (file.size <= SINGLE_PUT_LIMIT) {
    const target = await api.presignUpload(bucket, key, file.type || undefined)
    onProgress?.({ loaded: 0, total: file.size, part: 1, parts: 1, phase: 'single' })
    await putPresigned(target.url, file, file.type || null, signal)
    onProgress?.({ loaded: file.size, total: file.size, part: 1, parts: 1, phase: 'single' })
    return
  }

  const parts = Math.ceil(file.size / PART_SIZE)
  const upload = await api.createMultipart(bucket, key, file.type || undefined)
  const completed: { partNumber: number; etag: string }[] = []

  try {
    for (let index = 0; index < parts; index += 1) {
      const start = index * PART_SIZE
      const end = Math.min(file.size, start + PART_SIZE)
      const partNumber = index + 1
      const target = await api.presignPart(bucket, upload.uploadId, partNumber)
      const etag = await putPresigned(target.url, file.slice(start, end), null, signal)
      if (!etag) {
        throw new Error(`Part ${partNumber} did not return an ETag.`)
      }

      completed.push({ partNumber, etag })
      onProgress?.({
        loaded: end,
        total: file.size,
        part: partNumber,
        parts,
        phase: 'multipart',
      })
    }

    await api.completeMultipart(bucket, upload.uploadId, completed)
  } catch (cause) {
    await api.abortMultipart(bucket, upload.uploadId).catch(() => undefined)
    throw cause
  }
}

/** Opens a presigned GET URL without holding a credential in the page. */
export async function downloadObject(bucket: string, key: string): Promise<void> {
  const target = await api.presignDownload(bucket, key)
  const anchor = document.createElement('a')
  anchor.href = target.url
  anchor.target = '_blank'
  anchor.rel = 'noopener'
  anchor.download = key.split('/').pop() || key
  document.body.appendChild(anchor)
  anchor.click()
  anchor.remove()
}

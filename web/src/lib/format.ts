import { i18n } from '@/i18n'

// Follow the console language rather than the browser: the UI can be switched
// independently of navigator.language.
function appLocale(): string {
  return i18n.global.locale.value
}

export function formatBytes(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined || Number.isNaN(bytes) || bytes < 0) {
    return '—'
  }
  if (bytes < 1024) {
    return `${bytes} B`
  }
  const units = ['KiB', 'MiB', 'GiB', 'TiB', 'PiB']
  let value = bytes / 1024
  let unit = 0
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024
    unit += 1
  }
  return `${value >= 100 ? value.toFixed(0) : value.toFixed(1)} ${units[unit]}`
}

export function formatCount(value: number | null | undefined): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return '—'
  }
  return new Intl.NumberFormat(appLocale()).format(value)
}

export function formatDateTime(value: string | number | null | undefined): string {
  if (value === null || value === undefined || value === '') {
    return '—'
  }
  const date = typeof value === 'number' ? new Date(value) : new Date(value)
  if (Number.isNaN(date.getTime())) {
    return '—'
  }
  return new Intl.DateTimeFormat(appLocale(), {
    dateStyle: 'medium',
    timeStyle: 'medium',
  }).format(date)
}

export function percent(used: number, total: number): number {
  if (!total || total <= 0) {
    return 0
  }
  return Math.min(100, Math.max(0, Math.round((used / total) * 1000) / 10))
}

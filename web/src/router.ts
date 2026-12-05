import { shallowRef } from 'vue'

export const ROUTE_NAMES = [
  'dashboard',
  'buckets',
  'health',
  'iam',
  'access-keys',
  'audit',
  'settings',
] as const

export type RouteName = (typeof ROUTE_NAMES)[number]

export type AppRoute = { name: RouteName } | { name: 'bucket'; bucket: string }

const known = new Set<string>(ROUTE_NAMES)

function safeDecode(segment: string): string {
  try {
    return decodeURIComponent(segment)
  } catch {
    return segment
  }
}

/**
 * The console is served under the mount point configured by
 * `S3SharpOptions.AdminUiPath` (default `/s3/admin`), and every route below it
 * returns the same document. Recover that prefix from the first URL the
 * browser loaded so history navigation works no matter where the app is
 * mounted.
 */
function detectBase(pathname: string): string {
  const segments = pathname.split('/').filter(Boolean)
  if (segments.length >= 2 && segments[segments.length - 2] === 'buckets') {
    return '/' + segments.slice(0, -2).join('/')
  }
  const last = segments[segments.length - 1]
  if (last && known.has(last)) {
    return '/' + segments.slice(0, -1).join('/')
  }
  return pathname.replace(/\/+$/, '')
}

export const APP_BASE = detectBase(window.location.pathname)

export function routeKey(route: AppRoute): string {
  return route.name === 'bucket' ? 'bucket' : route.name
}

export function routeHref(route: AppRoute): string {
  if (route.name === 'bucket') {
    return `/buckets/${encodeURIComponent(route.bucket)}`
  }
  return route.name === 'dashboard' ? '/dashboard' : `/${route.name}`
}

export function routePath(route: AppRoute): string {
  return APP_BASE + routeHref(route)
}

export function parseRoute(pathname: string): AppRoute {
  let rest = pathname
  if (APP_BASE && rest.startsWith(APP_BASE)) {
    rest = rest.slice(APP_BASE.length)
  }

  const segments = rest.split('/').filter(Boolean).map(safeDecode)
  const head = segments[0]

  if (head === 'buckets') {
    return segments[1] ? { name: 'bucket', bucket: segments[1] } : { name: 'buckets' }
  }

  for (const name of ROUTE_NAMES) {
    if (head === name) {
      return { name }
    }
  }

  return { name: 'dashboard' }
}

export const currentRoute = shallowRef<AppRoute>(parseRoute(window.location.pathname))

let started = false

export function startRouter(): void {
  if (started) {
    return
  }
  started = true
  window.addEventListener('popstate', () => {
    currentRoute.value = parseRoute(window.location.pathname)
  })
}

export function navigate(route: AppRoute, options: { replace?: boolean } = {}): void {
  const target = routePath(route)
  if (target !== window.location.pathname) {
    if (options.replace) {
      window.history.replaceState({}, '', target)
    } else {
      window.history.pushState({}, '', target)
    }
  }
  currentRoute.value = route
}

export function bucketRoute(bucket: string): AppRoute {
  return { name: 'bucket', bucket }
}

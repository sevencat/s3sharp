import type { AppRoute, RouteName } from '@/router'

export interface AccessContext {
  isAdmin: boolean
  canAudit: boolean
}

/**
 * Page visibility and the server-side role gates must agree: the console API
 * answers 403 for anything the role cannot read, so the UI hides those routes
 * instead of rendering an empty shell.
 */
export function canOpenRoute(route: AppRoute | RouteName, access: AccessContext): boolean {
  const name = typeof route === 'string' ? route : route.name
  switch (name) {
    case 'health':
    case 'audit':
      return access.canAudit
    case 'access-keys':
    case 'iam':
    case 'settings':
      return access.isAdmin
    default:
      return true
  }
}

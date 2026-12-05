export type ConsoleRole = 'readOnly' | 'auditor' | 'operator' | 'admin'

const RANK: Record<ConsoleRole, number> = {
  readOnly: 0,
  auditor: 1,
  operator: 2,
  admin: 3,
}

export function hasRole(actual: string | null | undefined, required: ConsoleRole): boolean {
  if (!actual) {
    return false
  }
  const rank = RANK[actual as ConsoleRole]
  return rank !== undefined && rank >= RANK[required]
}

export function roleKey(role: string | null | undefined): ConsoleRole {
  return role && role in RANK ? (role as ConsoleRole) : 'readOnly'
}

import { useI18n } from 'vue-i18n'

import { ApiError } from './api'

/**
 * Turns anything thrown by the API client into a sentence a person can read.
 * Known error codes go through the locale files; anything else keeps the
 * server's own message so an unexpected failure is never swallowed.
 */
export function useErrorText(): (cause: unknown) => string {
  const { t, te } = useI18n()

  return (cause: unknown): string => {
    if (cause instanceof ApiError) {
      const key = `errors.${cause.code}`
      if (te(key)) {
        return t(key)
      }
      return cause.message || cause.code
    }
    return cause instanceof Error ? cause.message : String(cause)
  }
}

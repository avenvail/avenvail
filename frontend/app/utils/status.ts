import type { BadgeProps } from '@nuxt/ui'
import type { UploadStatus } from '~/composables/useUploads'

export interface StatusStyle {
  color: NonNullable<BadgeProps['color']>
  icon: string
}

export type LinkState = 'active' | 'expired' | 'revoked'
export type AccessState = 'private' | 'shared'

export const linkStatus: Record<LinkState, StatusStyle> = {
  active: { color: 'neutral', icon: 'i-lucide-link' },
  expired: { color: 'neutral', icon: 'i-lucide-link-2-off' },
  revoked: { color: 'neutral', icon: 'i-lucide-link-2-off' },
}

export const tokenStatus: Record<LinkState, StatusStyle> = {
  active: { color: 'success', icon: 'i-lucide-check' },
  expired: { color: 'neutral', icon: 'i-lucide-clock' },
  revoked: { color: 'neutral', icon: 'i-lucide-ban' },
}

export const accessStatus: Record<AccessState, StatusStyle> = {
  private: { color: 'neutral', icon: 'i-lucide-lock' },
  shared: { color: 'neutral', icon: 'i-lucide-link' },
}

export const uploadStatus: Record<UploadStatus, StatusStyle> = {
  queued: { color: 'neutral', icon: 'i-lucide-clock' },
  uploading: { color: 'info', icon: 'i-lucide-upload' },
  done: { color: 'success', icon: 'i-lucide-check' },
  failed: { color: 'error', icon: 'i-lucide-circle-alert' },
  canceled: { color: 'neutral', icon: 'i-lucide-circle-x' },
  processing: { color: 'info', icon: 'i-lucide-loader' },
  quarantined: { color: 'warning', icon: 'i-lucide-shield-alert' },
  discarded: { color: 'error', icon: 'i-lucide-circle-x' },
}

export const statusText: Record<StatusStyle['color'], string> = {
  primary: 'text-primary',
  secondary: 'text-secondary',
  success: 'text-success',
  info: 'text-info',
  warning: 'text-warning',
  error: 'text-error',
  neutral: 'text-muted',
}

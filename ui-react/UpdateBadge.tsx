import { useDesktopUpdate } from './useDesktopUpdate'
import './updateBadge.css'

type UpdateBadgeProps = {
  installedPort?: number | string
  localUpdatePending?: boolean
  onOpenHistory?: () => void
  onLocalRefresh?: () => void
}

export function UpdateBadge({
  installedPort,
  localUpdatePending = false,
  onOpenHistory,
  onLocalRefresh,
}: UpdateBadgeProps) {
  const desktopUpdate = useDesktopUpdate(installedPort)
  const updateStatus = desktopUpdate.state.status
  const hasDesktopUpdate = desktopUpdate.available
    && (updateStatus === 'available' || updateStatus === 'downloading' || updateStatus === 'ready' || updateStatus === 'applying')
  const hasLocalUpdate = !hasDesktopUpdate && localUpdatePending

  if (!hasDesktopUpdate && !hasLocalUpdate) return null

  const updatePercent = Math.max(0, Math.min(100, Math.round(desktopUpdate.state.progress ?? 0)))
  const tooltip = hasDesktopUpdate
    ? (updateStatus === 'downloading'
      ? `更新中 ${updatePercent}%`
      : updateStatus === 'applying'
        ? '正在更新…'
        : '有可用更新')
    : '有可用更新'

  const ariaLabel = hasDesktopUpdate
    ? (updateStatus === 'ready'
      ? `v${desktopUpdate.state.version ?? ''} 有可用更新，点击立即重启更新`
      : updateStatus === 'available'
        ? `发现新版本 v${desktopUpdate.state.version ?? ''}，点击下载并更新`
        : updateStatus === 'downloading'
          ? `正在后台下载 v${desktopUpdate.state.version ?? ''}（${updatePercent}%）`
          : '正在安装更新并准备重启')
    : '有可用更新，点击刷新'

  const handleClick = () => {
    if (hasDesktopUpdate) {
      if (updateStatus === 'ready') desktopUpdate.post('desktop-update:apply')
      else if (updateStatus === 'available') desktopUpdate.post('desktop-update:download')
      else if (updateStatus === 'downloading') onOpenHistory?.()
      return
    }
    if (onLocalRefresh) onLocalRefresh()
    else window.location.reload()
  }

  return (
    <button
      type="button"
      className={`drk-update-btn is-${hasDesktopUpdate ? updateStatus : 'ready'}`}
      onClick={handleClick}
      disabled={hasDesktopUpdate && updateStatus === 'applying'}
      aria-label={ariaLabel}
    >
      <span className="drk-update-btn__circle" aria-hidden="true">
        <svg className="drk-update-btn__icon" viewBox="0 0 16 16" fill="none">
          <path
            d="M8 2.75v6.75m0 0-2.75-2.75M8 9.5l2.75-2.75M3.25 11.25v1a1 1 0 0 0 1 1h7.5a1 1 0 0 0 1-1v-1"
            stroke="currentColor"
            strokeWidth="1.6"
            strokeLinecap="round"
            strokeLinejoin="round"
          />
        </svg>
      </span>
      <span className="drk-update-btn__tooltip" role="tooltip">{tooltip}</span>
    </button>
  )
}

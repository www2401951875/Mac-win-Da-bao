import { useEffect, useState } from 'react'

export type DesktopUpdateStatus =
  | 'idle'
  | 'checking'
  | 'available'
  | 'downloading'
  | 'ready'
  | 'applying'
  | 'up-to-date'
  | 'error'

export type DesktopUpdateState = {
  status: DesktopUpdateStatus
  version?: string
  summary?: string
  details?: string[]
  size?: number
  progress?: number
  message?: string
  autoDownload?: boolean
}

type DesktopWebView = { postMessage: (message: string) => void }
type DesktopWindow = Window & {
  chrome?: { webview?: DesktopWebView }
  __desktopUpdateState?: DesktopUpdateState
}

const DEFAULT_STATE: DesktopUpdateState = { status: 'idle', autoDownload: true }

function getDesktopBridge(): DesktopWebView | undefined {
  return (window as DesktopWindow).chrome?.webview
}

export function isDesktopUpdaterAvailable(installedPort?: number | string): boolean {
  if (!getDesktopBridge()) return false
  if (installedPort === undefined) return location.port !== ''
  return location.port === String(installedPort)
}

export function postDesktopUpdateAction(action: string): void {
  getDesktopBridge()?.postMessage(action)
}

export function useDesktopUpdate(installedPort?: number | string) {
  const available = isDesktopUpdaterAvailable(installedPort)
  const [state, setState] = useState<DesktopUpdateState>(
    () => (window as DesktopWindow).__desktopUpdateState ?? DEFAULT_STATE,
  )

  useEffect(() => {
    const sync = (event?: Event) => {
      const next = (event as CustomEvent<DesktopUpdateState> | undefined)?.detail
        ?? (window as DesktopWindow).__desktopUpdateState
      if (next) setState(next)
    }
    window.addEventListener('desktop-update-state', sync)
    if (available) postDesktopUpdateAction('desktop-update:state')
    return () => window.removeEventListener('desktop-update-state', sync)
  }, [available])

  return { state, available, post: postDesktopUpdateAction }
}

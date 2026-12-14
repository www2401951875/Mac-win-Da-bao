import { useEffect, useRef, useState } from 'react'
import { useDesktopUpdate } from './useDesktopUpdate'
import './releaseDialog.css'

export type ReleaseCheckItem = {
  label: string
  status: 'passed' | 'failed' | string
  evidence?: string
}

export type ReleaseItem = {
  id: string
  version: string
  updatedAt: string
  status: 'verified' | 'imported' | 'pending' | string
  notes?: {
    summary: string
    details: string[]
    limitations?: string[]
  } | null
  checks?: ReleaseCheckItem[]
  distribution?: { status: string; tag?: string }
}

type ReleaseDialogProps = {
  currentVersion: string
  installedVersion?: string
  releases: ReleaseItem[]
  installedPort?: number | string
  changelogUrl?: string
  onClose: () => void
}

export function ReleaseDialog({
  currentVersion,
  installedVersion,
  releases,
  installedPort,
  changelogUrl,
  onClose,
}: ReleaseDialogProps) {
  const desktopUpdate = useDesktopUpdate(installedPort)
  const dialog = useRef<HTMLDialogElement>(null)
  const [selected, setSelected] = useState(() => releases[0]?.id ?? '')

  useEffect(() => {
    dialog.current?.showModal()
  }, [])

  const record = releases.find(item => item.id === selected) ?? releases[0]
  const statusLabel = (item: ReleaseItem) =>
    item.status === 'verified' ? '已验收' : item.status === 'imported' ? '历史基线' : '待验收'
  const badgeClass = (item: ReleaseItem) =>
    item.status === 'verified' ? 'is-verified' : item.status === 'imported' ? 'is-imported' : 'is-pending'

  const updateStatus = desktopUpdate.state.status
  const updateBusy = updateStatus === 'checking' || updateStatus === 'downloading' || updateStatus === 'applying'
  const updateNote = updateStatus === 'checking'
    ? '正在检查更新…'
    : updateStatus === 'downloading'
      ? `正在后台下载 v${desktopUpdate.state.version ?? ''}（${Math.max(0, Math.min(100, Math.round(desktopUpdate.state.progress ?? 0)))}%）`
      : updateStatus === 'ready'
        ? `v${desktopUpdate.state.version ?? ''} 已下载就绪`
        : updateStatus === 'up-to-date'
          ? (desktopUpdate.state.message || '已是最新版本')
          : updateStatus === 'error'
            ? (desktopUpdate.state.message || '检查更新失败')
            : ''

  return (
    <dialog ref={dialog} className="drk-release-dialog" aria-label="版本更新记录" onCancel={onClose} onClose={onClose}>
      <header className="drk-release-dialog__header">
        <div>
          <h2>版本更新记录</h2>
          <p className="drk-release-dialog__subtitle">
            当前页面 v{currentVersion}{installedVersion ? ` · 本机程序 v${installedVersion}` : ''}
          </p>
        </div>
        <button type="button" className="drk-release-dialog__close" onClick={onClose} aria-label="关闭版本更新记录">×</button>
      </header>

      <div className="drk-release-dialog__body">
        <nav aria-label="选择版本">
          {releases.map(item => (
            <button type="button" key={item.id} aria-pressed={item.id === record?.id} onClick={() => setSelected(item.id)}>
              <div className="drk-release-dialog__nav-top">
                <strong>v{item.version}</strong>
                <span className={`drk-release-dialog__badge ${badgeClass(item)}`}>{statusLabel(item)}</span>
              </div>
              <span className="drk-release-dialog__nav-summary">{item.notes?.summary ?? '版本更新'}</span>
            </button>
          ))}
        </nav>

        {record ? (
          <article>
            <h3>v{record.version} · {record.notes?.summary ?? '版本更新'}</h3>
            <div className="drk-release-dialog__meta">
              <span className={`drk-release-dialog__badge ${badgeClass(record)}`}>{statusLabel(record)}</span>
              {record.distribution ? (
                <span className="drk-release-dialog__meta-pill">
                  {record.distribution.status === 'published' ? `已发布 ${record.distribution.tag ?? ''}` : '本机版本'}
                </span>
              ) : null}
              <time className="drk-release-dialog__meta-time">
                {new Date(record.updatedAt).toLocaleString('zh-CN', { hour12: false })}
              </time>
            </div>

            <h4>更新内容</h4>
            {record.notes?.details?.length
              ? <ul>{record.notes.details.map((text, idx) => <li key={idx}>{text}</li>)}</ul>
              : <p className="drk-release-dialog__muted">暂无更新说明。</p>}

            {record.notes?.limitations?.length ? (
              <>
                <h4>说明与限制</h4>
                <ul>{record.notes.limitations.map((text, idx) => <li key={idx}>{text}</li>)}</ul>
              </>
            ) : null}

            {record.checks?.length ? (
              <>
                <h4>验证结果</h4>
                <ul className="drk-release-dialog__checks">
                  {record.checks.map(check => (
                    <li key={check.label}>
                      <span className="drk-release-dialog__check-head">
                        <span className={`drk-release-dialog__dot is-${check.status}`} aria-hidden="true" />
                        <strong>{check.label}</strong>
                        <em>{check.status === 'passed' ? '通过' : '未通过'}</em>
                      </span>
                      {check.evidence ? <small title={check.evidence}>{check.evidence}</small> : null}
                    </li>
                  ))}
                </ul>
              </>
            ) : null}
          </article>
        ) : null}
      </div>

      <footer>
        <div className="drk-release-dialog__footer-left">
          {desktopUpdate.available ? (
            <div className="drk-release-dialog__updates">
              <label className="drk-release-dialog__auto-update">
                <input
                  type="checkbox"
                  checked={desktopUpdate.state.autoDownload !== false}
                  onChange={e => desktopUpdate.post(e.target.checked ? 'desktop-update:auto-download:on' : 'desktop-update:auto-download:off')}
                />
                自动下载更新
              </label>
              {updateStatus === 'ready' ? (
                <button type="button" className="drk-release-dialog__apply" onClick={() => desktopUpdate.post('desktop-update:apply')}>
                  立即重启更新 v{desktopUpdate.state.version}
                </button>
              ) : null}
              <button type="button" className="drk-release-dialog__btn" disabled={updateBusy} onClick={() => desktopUpdate.post('desktop-update:check')}>
                检查更新
              </button>
              {updateNote ? <span className={`drk-release-dialog__note${updateStatus === 'error' ? ' is-error' : ''}`}>{updateNote}</span> : null}
            </div>
          ) : null}
          {changelogUrl ? (
            <a className="drk-release-dialog__link" href={changelogUrl} target="_blank" rel="noreferrer">查看完整更新日志</a>
          ) : null}
        </div>
        <button type="button" className="drk-release-dialog__btn" onClick={onClose}>关闭</button>
      </footer>
    </dialog>
  )
}

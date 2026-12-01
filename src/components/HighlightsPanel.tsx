import { useEffect, useMemo, useState } from 'react'
import type { HighlightKind, HighlightsResult, HighlightWindow, Job, MediaInfo, OverlayRegion } from '../types'
import { api } from '../api'
import { shortTimecode } from '../format'

const BADGES: Record<HighlightKind, { label: string; className: string }> = {
  solid: { label: 'Rock solid', className: 'hl-badge-solid' },
  shaky: { label: 'Shaky', className: 'hl-badge-shaky' },
  dip: { label: 'Heavy dip', className: 'hl-badge-dip' },
}

const KIND_ORDER: HighlightKind[] = ['solid', 'shaky', 'dip']

const LAYOUTS: { id: 'fit' | 'crop'; label: string; blurb: string }[] = [
  {
    id: 'fit',
    label: 'Fit',
    blurb: 'Whole frame at full width, blurred fill above and below. Nothing is cropped away.',
  },
  {
    id: 'crop',
    label: 'Crop',
    blurb: 'Fills the frame edge to edge. Loses both side thirds, including the outer HUD.',
  },
]

interface HighlightsPanelProps {
  info: MediaInfo | null
  job: Job | null
  layout: 'fit' | 'crop'
  onLayout: (layout: 'fit' | 'crop') => void
  onScan: (force: boolean) => Promise<void>
  onExport: (windows: HighlightWindow[], overlay: OverlayRegion, layout: 'fit' | 'crop') => Promise<void>
  onShowLog: (id: string) => void
  onError: (message: string) => void
}

export default function HighlightsPanel({
  info,
  job,
  layout,
  onLayout,
  onScan,
  onExport,
  onShowLog,
  onError,
}: HighlightsPanelProps) {
  const [busy, setBusy] = useState(false)
  const [selected, setSelected] = useState<Record<string, boolean>>({})

  const running = job?.status === 'running' || job?.status === 'queued'
  const result = job?.status === 'done' ? ((job.result as unknown as HighlightsResult | null) ?? null) : null
  const windows = result?.windows ?? []

  // A fresh scan starts with every window ticked: the point is to take what the
  // analyser found, then drop the ones that do not fit the episode.
  useEffect(() => {
    if (!result) return
    setSelected(Object.fromEntries(result.windows.map((entry) => [entry.id, true])))
  }, [result])

  const chosen = useMemo(() => windows.filter((entry) => selected[entry.id]), [windows, selected])

  const grouped = useMemo(() => {
    return KIND_ORDER.map((kind) => ({
      kind,
      entries: windows.filter((entry) => entry.kind === kind).sort((a, b) => b.score - a.score),
    })).filter((group) => group.entries.length)
  }, [windows])

  const scan = async (force: boolean) => {
    if (!info) {
      onError('Open a recording first')
      return
    }
    setBusy(true)
    try {
      await onScan(force)
    } catch (err) {
      onError(err instanceof Error ? err.message : String(err))
    } finally {
      setBusy(false)
    }
  }

  const toggle = (id: string) => setSelected((current) => ({ ...current, [id]: !current[id] }))

  const setAll = (value: boolean) =>
    setSelected(Object.fromEntries(windows.map((entry) => [entry.id, value])))

  if (!info) {
    return (
      <div className="panel-empty">
        <p>Open a recording to pull Shorts out of it.</p>
      </div>
    )
  }

  if (!info.video) {
    return (
      <div className="panel-empty">
        <p>This file has no picture to cut.</p>
      </div>
    )
  }

  return (
    <div className="panel highlights-panel">
      <section className="block">
        <h3>Highlights</h3>
        <p className="hint">
          Reads the recording once and finds 20–60 second windows worth posting on their own. Repeated frames give the
          framerate the game actually held, so rock-solid stretches and shaky ones both surface.
        </p>

        <div className="mode-switch">
          {LAYOUTS.map((entry) => (
            <button
              key={entry.id}
              type="button"
              className={`mode-btn ${layout === entry.id ? 'active' : ''}`}
              onClick={() => onLayout(entry.id)}
            >
              <span className="mode-label">{entry.label}</span>
              <span className="mode-blurb">{entry.blurb}</span>
            </button>
          ))}
        </div>

        <button type="button" className="btn btn-primary" onClick={() => scan(false)} disabled={busy || running}>
          {running
            ? `Scanning… ${Math.round(job?.progress ?? 0)}%`
            : busy
              ? 'Starting…'
              : result
                ? 'Scan again'
                : 'Scan this recording'}
        </button>

        {result && (
          <button type="button" className="btn btn-block btn-ghost" onClick={() => scan(true)} disabled={running}>
            Ignore the cached scan and read the file again
          </button>
        )}

        {job?.status === 'error' && <p className="error-text">{job.error}</p>}
      </section>

      {result && (
        <section className="block">
          <div className="block-head">
            <h3>Found {windows.length}</h3>
            <button type="button" className="btn btn-xs btn-ghost" onClick={() => onShowLog(job!.id)}>
              Log
            </button>
          </div>

          <div className="stat-row">
            <div className="stat">
              <strong>{result.cap}</strong>
              <span>fps held</span>
            </div>
            <div className="stat">
              <strong>{windows.filter((entry) => entry.kind === 'solid').length}</strong>
              <span>rock solid</span>
            </div>
            <div className="stat">
              <strong>{windows.filter((entry) => entry.kind !== 'solid').length}</strong>
              <span>worth a look</span>
            </div>
          </div>

          <p className="hint">
            {Math.round(result.frozenSeconds / 60)} min of still picture (menus, loads, pauses) was left out of the
            ranking.
          </p>

          {!windows.length && (
            <p className="hint">
              Nothing stood out: the recording held one steady framerate with no clear dips or stutters. Trim a window
              by hand instead.
            </p>
          )}

          {grouped.map((group) => (
            <div key={group.kind} className="hl-group">
              <h4 className="hl-group-head">
                {BADGES[group.kind].label}
                <span className="muted small"> · {group.entries.length}</span>
              </h4>
              {group.entries.map((entry) => (
                <label key={entry.id} className={`hl-item ${selected[entry.id] ? 'on' : ''}`}>
                  <input type="checkbox" checked={Boolean(selected[entry.id])} onChange={() => toggle(entry.id)} />
                  <img
                    className="hl-thumb"
                    src={api.thumbUrl(info.path, entry.start + Math.min(4, (entry.end - entry.start) / 3), 240)}
                    alt=""
                    loading="lazy"
                  />
                  <span className="hl-body">
                    <span className="hl-title">
                      {shortTimecode(entry.start)} – {shortTimecode(entry.end)}
                      <span className="muted small"> · {Math.round(entry.end - entry.start)}s</span>
                    </span>
                    <span className={`hl-badge ${BADGES[entry.kind].className}`}>{BADGES[entry.kind].label}</span>
                    <span className="hl-note">{entry.note}</span>
                  </span>
                </label>
              ))}
            </div>
          ))}

          {windows.length > 0 && (
            <>
              <div className="hl-actions">
                <button type="button" className="btn btn-xs btn-ghost" onClick={() => setAll(true)}>
                  All
                </button>
                <button type="button" className="btn btn-xs btn-ghost" onClick={() => setAll(false)}>
                  None
                </button>
                <span className="muted small">
                  {chosen.length} of {windows.length} selected
                </span>
              </div>

              <button
                type="button"
                className="btn btn-primary btn-block"
                disabled={!chosen.length}
                onClick={async () => {
                  try {
                    await onExport(chosen, result.overlay, layout)
                  } catch (err) {
                    onError(err instanceof Error ? err.message : String(err))
                  }
                }}
              >
                Export {chosen.length} vertical clip{chosen.length === 1 ? '' : 's'}
              </button>
              <p className="hint">
                {layout === 'fit'
                  ? '1080×1920 with the whole frame at full width and the overlay pinned near the top.'
                  : '1080×1920 filled with picture, overlay pinned near the top.'}{' '}
                Queued like any other export, into your output folder.
              </p>
            </>
          )}
        </section>
      )}
    </div>
  )
}

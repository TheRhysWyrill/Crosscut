import crypto from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'
import { spawn } from 'node:child_process'
import { CACHE_DIR, ensureDir, safeName, settings, uniquePath } from './config.mjs'
import { tools } from './bin.mjs'
import { probe } from './probe.mjs'
import { runFfmpeg } from './proc.mjs'

/**
 * Highlight scanning.
 *
 * A capture is read once at 320x180 grey and every frame is compared with the
 * one before it. A repeated frame means the game did not present a new picture,
 * so the gap between two distinct frames is that frame's real display time --
 * the same number RTSS prints, recovered from the recording alone. Nothing here
 * needs the numbers burned into the overlay, OCR or a model.
 *
 * MangoHud redraws its text every frame, so the overlay band is cut away before
 * comparing: otherwise every frame looks new and a still menu reads as a
 * perfect framerate.
 */

const SCAN_W = 320
const SCAN_H = 180
const FRAME_BYTES = SCAN_W * SCAN_H

/** Mean pixel delta below which a frame counts as a repeat of the last one. */
const REPEAT_DELTA = 2
/** A whole second below this is a still picture (menu, load, pause), not a slow game. */
const FROZEN_DELTA = 0.4
/** A gap between two distinct frames longer than this is a load, not a slow frame. */
const STALL_MS = 500

export const MIN_WINDOW = 20
export const MAX_WINDOW = 60

const SCAN_CACHE = path.join(CACHE_DIR, 'highlights')

function signature(file, extra = '') {
  const stat = fs.statSync(file)
  return crypto
    .createHash('sha1')
    .update(`${path.resolve(file)}|${stat.size}|${stat.mtimeMs}|${extra}`)
    .digest('hex')
}

/**
 * Where the performance overlay sits, as a guess from the frame size: a single
 * line across the top, centred, as MangoHud draws it. The scan refines the
 * horizontal edges from a real frame below.
 */
export function overlayRegion(info, widthFraction = 0.62) {
  const width = Number(info?.video?.width) || 1920
  const height = Number(info?.video?.height) || 1080
  const w = Math.max(64, Math.round((width * widthFraction) / 2) * 2)
  const h = Math.max(16, Math.round((height * 0.055) / 2) * 2)
  return { x: Math.round((width - w) / 2), y: 0, w, h }
}

function clamp(value, min, max) {
  return Math.max(min, Math.min(max, value))
}

function median(values) {
  if (!values.length) return 0
  const sorted = [...values].sort((a, b) => a - b)
  const mid = sorted.length >> 1
  return sorted.length % 2 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2
}

function percentile(values, p) {
  if (!values.length) return 0
  const sorted = [...values].sort((a, b) => a - b)
  return sorted[clamp(Math.round((sorted.length - 1) * p), 0, sorted.length - 1)]
}

function lowerBound(times, value) {
  let low = 0
  let high = times.length
  while (low < high) {
    const mid = (low + high) >> 1
    if (times[mid] < value) low = mid + 1
    else high = mid
  }
  return low
}

/**
 * Read one frame and measure where the overlay's text actually starts and ends,
 * so the pinned copy can be cropped tight instead of carrying empty padding that
 * shrinks the numbers once it is scaled up.
 */
function detectOverlayWidth(file, info, base) {
  return new Promise((resolve) => {
    const probeW = 1280
    const probeH = Math.max(2, Math.round((probeW * (info.video?.height || 1080)) / (info.video?.width || 1920)))
    const bandRows = Math.max(4, Math.round(probeH * 0.055))
    const seek = (info.duration || 0) * 0.35
    const args = [
      '-v', 'error', '-nostdin',
      '-ss', seek.toFixed(2), '-i', file,
      '-frames:v', '1',
      '-vf', `crop=iw:${bandRows}:0:0,scale=${probeW}:${bandRows}:flags=neighbor`,
      '-pix_fmt', 'rgb24', '-f', 'rawvideo', '-',
    ]
    const child = spawn(tools().ffmpeg, args, { windowsHide: true })
    const chunks = []
    child.stdout.on('data', (chunk) => chunks.push(chunk))
    child.on('error', () => resolve(base))
    child.on('close', () => {
      const buffer = Buffer.concat(chunks)
      if (buffer.length < probeW * bandRows * 3) {
        resolve(base)
        return
      }
      // A column belongs to the overlay when it holds a bright, saturated pixel.
      const columns = new Array(probeW).fill(0)
      for (let y = 0; y < bandRows; y += 1) {
        for (let x = 0; x < probeW; x += 1) {
          const i = (y * probeW + x) * 3
          const r = buffer[i]
          const g = buffer[i + 1]
          const b = buffer[i + 2]
          const max = Math.max(r, g, b)
          const min = Math.min(r, g, b)
          if (max >= 190 && max - min >= 40) columns[x] = 1
        }
      }
      let first = -1
      let last = -1
      for (let x = 0; x < probeW; x += 1) {
        if (columns[x]) {
          if (first < 0) first = x
          last = x
        }
      }
      if (first < 0 || last < 0) {
        resolve(base)
        return
      }
      const scale = (info.video?.width || probeW) / probeW
      const pad = Math.round(14 * scale)
      const x = clamp(Math.round(first * scale) - pad, 0, (info.video?.width || probeW) - 8)
      const right = clamp(Math.round(last * scale) + pad, x + 8, info.video?.width || probeW)
      const width = Math.round((right - x) / 2) * 2
      // Reject a detection that grabbed the whole frame or almost nothing.
      if (width < (info.video?.width || probeW) * 0.15 || width > (info.video?.width || probeW) * 0.95) {
        resolve(base)
        return
      }
      resolve({ x, y: base.y, w: width, h: base.h })
    })
  })
}

/**
 * Decode the file once, streaming grey frames, and build a per-second picture of
 * what the game was doing.
 */
function readCapture({ file, info, overlay, ctx }) {
  return new Promise((resolve, reject) => {
    const fps = info.video?.fps || 60
    const duration = info.duration || 0
    const totalFrames = Math.max(1, Math.round(duration * fps))
    // The overlay is cut away first: its changing numbers are not motion.
    const filter = `crop=iw:ih-${overlay.h}:0:${overlay.h},scale=${SCAN_W}:${SCAN_H}:flags=fast_bilinear,format=gray`
    const args = ['-v', 'error', '-nostdin', '-i', file, '-an', '-vf', filter, '-f', 'rawvideo', '-']

    const child = spawn(tools().ffmpeg, args, { windowsHide: true })
    ctx.onChild?.(child)

    const seconds = []
    const gapTimes = []
    const gapMs = []

    let leftover = Buffer.alloc(0)
    let prev = null
    let frame = 0
    let lastDistinct = 0
    let bucket = { frames: 0, distinct: 0, motion: 0, motionCount: 0, maxDelta: 0 }
    let rejected = ''

    child.stderr.on('data', (chunk) => {
      rejected = (rejected + chunk.toString()).slice(-800)
    })

    child.stdout.on('data', (chunk) => {
      const buffer = leftover.length ? Buffer.concat([leftover, chunk]) : chunk
      const usable = buffer.length - (buffer.length % FRAME_BYTES)
      for (let offset = 0; offset < usable; offset += FRAME_BYTES) {
        const view = buffer.subarray(offset, offset + FRAME_BYTES)
        frame += 1
        if (prev) {
          let sum = 0
          for (let i = 0; i < FRAME_BYTES; i += 1) sum += Math.abs(view[i] - prev[i])
          const delta = sum / FRAME_BYTES
          if (delta > bucket.maxDelta) bucket.maxDelta = delta
          if (delta >= REPEAT_DELTA) {
            const gap = frame - lastDistinct
            const ms = (gap / fps) * 1000
            bucket.distinct += 1
            bucket.motion += delta
            bucket.motionCount += 1
            gapTimes.push(frame / fps)
            gapMs.push(ms)
            lastDistinct = frame
          }
        } else {
          lastDistinct = frame
        }
        bucket.frames += 1
        if (frame % Math.round(fps) === 0) {
          seconds.push(bucket)
          bucket = { frames: 0, distinct: 0, motion: 0, motionCount: 0, maxDelta: 0 }
          if (ctx.isCanceled?.()) {
            child.kill('SIGKILL')
            return
          }
          if (frame % Math.round(fps * 10) === 0) {
            ctx.progress(Math.min(96, (frame / totalFrames) * 96), {
              scanned: Math.round(frame / fps),
            })
          }
        }
        prev = Buffer.from(view)
      }
      leftover = buffer.subarray(usable)
    })

    child.on('error', reject)
    child.on('close', (code) => {
      if (ctx.isCanceled?.()) {
        reject(new Error('Canceled'))
        return
      }
      if (code !== 0 && frame === 0) {
        reject(new Error(rejected.trim() || 'FFmpeg could not read this recording'))
        return
      }
      if (bucket.frames > 0) seconds.push(bucket)
      resolve({ fps, seconds, gapTimes, gapMs, rejected })
    })
  })
}

function runsOf(flags, minimum) {
  const found = []
  let start = -1
  for (let i = 0; i < flags.length; i += 1) {
    if (flags[i]) {
      if (start < 0) start = i
    } else if (start >= 0) {
      found.push([start, i])
      start = -1
    }
  }
  if (start >= 0) found.push([start, flags.length])

  const merged = []
  for (const run of found) {
    const last = merged[merged.length - 1]
    if (last && run[0] - last[1] <= 3) last[1] = run[1]
    else merged.push([run[0], run[1]])
  }
  return merged.filter(([from, to]) => to - from >= minimum)
}

/**
 * Frametime facts for one window, in the same terms a framerate overlay uses.
 *
 * A gap longer than half a second is not a slow frame, it is a load or a pause
 * that happened to sit inside the window: dropped, so one menu cannot decide the
 * badge. Jitter is measured from percentiles rather than a standard deviation
 * for the same reason -- one outlier should not outweigh the rest of the clip.
 */
function windowStats({ gapTimes, gapMs, seconds, start, end, cap = 0 }) {
  const from = lowerBound(gapTimes, start)
  const to = lowerBound(gapTimes, end)
  const raw = gapMs.slice(from, to)
  const gaps = raw.filter((value) => value <= STALL_MS)
  if (gaps.length < 10) return null

  const gapMedian = median(gaps)
  // Throughput, not the middle frame: a clip that alternates 60 and 30 should
  // read as roughly 45, the way the eye sees it, not as a clean 60.
  const gapMean = gaps.reduce((sum, value) => sum + value, 0) / gaps.length
  const fps = gapMean > 0 ? 1000 / gapMean : 0
  const slowest = percentile(gaps, 0.99)
  const p90 = percentile(gaps, 0.9)
  const jitter = gapMedian > 0 ? ((p90 - gapMedian) / gapMedian) * 100 : 0
  const stutters = gaps.filter((value) => value > gapMedian * 1.4).length
  const slowEdge = cap > 0 ? 1000 / (cap * 0.8) : gapMedian * 1.25
  const slowShare = gaps.filter((value) => value > slowEdge).length / gaps.length

  const fromSecond = clamp(Math.floor(start), 0, Math.max(0, seconds.length - 1))
  const toSecond = clamp(Math.ceil(end), 0, seconds.length)
  const slice = seconds.slice(fromSecond, toSecond)
  const motion = slice.length
    ? slice.reduce((sum, second) => sum + (second.motionCount ? second.motion / second.motionCount : 0), 0) / slice.length
    : 0
  const frozen = slice.length
    ? slice.filter((second) => second.frames > 0 && second.maxDelta < FROZEN_DELTA).length / slice.length
    : 0

  return {
    fps: Math.round(fps * 10) / 10,
    lowFps: slowest > 0 ? Math.round((1000 / slowest) * 10) / 10 : 0,
    jitter: Math.round(jitter * 10) / 10,
    stutters,
    stuttersPerMinute: Math.round((stutters / Math.max(0.5, end - start)) * 60),
    slowShare: Math.round(slowShare * 100),
    motion: Math.round(motion * 10) / 10,
    frozen,
  }
}

/**
 * A window is judged on what actually happened inside it: a real share of the
 * clip below four fifths of the framerate the recording otherwise held is a dip,
 * uneven spacing at that framerate is shaky, and nothing is solid by default.
 */
function classify(stats, cap) {
  if (stats.slowShare >= 15) return 'dip'
  if (stats.fps > 0 && stats.fps < cap * 0.9) return 'dip'
  if (stats.jitter >= 12 || stats.stuttersPerMinute >= 20) return 'shaky'
  return 'solid'
}

function noteFor(kind, stats, cap) {
  if (kind === 'dip') return `${stats.slowShare}% of it under ${Math.round(cap * 0.8)} fps · worst frame ${stats.lowFps} fps`
  if (kind === 'shaky') return `${stats.fps} fps but uneven · ${stats.stuttersPerMinute} hitches a minute`
  return `${stats.fps} fps, steady · ${stats.lowFps} fps 1% low`
}

export async function scanHighlights(ctx, params) {
  const file = params?.source
  if (!file || !fs.existsSync(file)) throw new Error('Source file is missing')
  const info = await probe(file)
  if (!info.video) throw new Error('This recording has no video to scan')

  const base = overlayRegion(info)
  const overlay = await detectOverlayWidth(file, info, base)
  const key = signature(file, `${info.duration}|${overlay.w}|v4`)

  ensureDir(SCAN_CACHE)
  const disk = path.join(SCAN_CACHE, `${key}.json`)
  if (params.force !== true) {
    try {
      const stored = JSON.parse(fs.readFileSync(disk, 'utf8'))
      if (Array.isArray(stored.windows) && stored.overlay) {
        ctx.log(`Reused the previous scan of ${path.basename(file)}`)
        return { outputs: [], result: stored }
      }
    } catch {
      /* not scanned yet */
    }
  }

  ctx.stage?.('Reading frames')
  ctx.log(`Scanning ${path.basename(file)} at ${info.video.width}x${info.video.height} ${info.video.fps} fps`)

  const { fps, seconds, gapTimes, gapMs } = await readCapture({ file, info, overlay, ctx })
  if (ctx.isCanceled?.()) throw new Error('Canceled')

  const valid = seconds.map((second) => second.frames > 0 && second.maxDelta >= FROZEN_DELTA)
  const perSecondFps = seconds.map((second) => second.distinct)
  const allFps = perSecondFps.filter((value, index) => valid[index] && value > 0)
  if (!allFps.length) throw new Error('Could not read any moving picture from this recording')

  const cap = Math.max(1, Math.round(percentile(allFps, 0.9)))
  const sessionGap = median(gapMs)
  const motionFloor = percentile(
    seconds.filter((_, index) => valid[index]).map((second) => (second.motionCount ? second.motion / second.motionCount : 0)),
    0.35,
  )

  const lowFlags = seconds.map((second, index) => valid[index] && second.distinct > 0 && second.distinct <= cap * 0.82)
  const shakyFlags = seconds.map((second, index) => {
    if (!valid[index] || lowFlags[index]) return false
    const sliceFrom = lowerBound(gapTimes, index)
    const sliceTo = lowerBound(gapTimes, index + 1)
    const gaps = gapMs.slice(sliceFrom, sliceTo).filter((value) => value <= STALL_MS)
    if (gaps.length < 4) return false
    const mid = median(gaps)
    const spread = mid > 0 ? (percentile(gaps, 0.9) - mid) / mid : 0
    const hitches = gaps.filter((value) => value > sessionGap * 1.4).length
    return spread > 0.18 || hitches >= Math.max(2, gaps.length * 0.12)
  })
  const solidFlags = seconds.map(
    (second, index) =>
      valid[index] &&
      !lowFlags[index] &&
      !shakyFlags[index] &&
      (second.motionCount ? second.motion / second.motionCount : 0) >= motionFloor,
  )

  const windows = []
  const addWindow = (start, length) => {
    const span = clamp(length, MIN_WINDOW, MAX_WINDOW)
    const from = clamp(start, 0, Math.max(0, info.duration - span))
    const stats = windowStats({ gapTimes, gapMs, seconds, start: from, end: from + span, cap })
    if (!stats || stats.frozen > 0.5) return
    // A window that is barely moving is a menu, a logo or a pause, whatever its
    // framerate says. It is not a clip anyone would post.
    if (stats.motion < motionFloor * 0.7) return
    // Where the window was suggested from is only a hint: the frames inside it
    // decide the badge, so a run of steady seconds that contains a real drop is
    // reported as a drop.
    const kind = classify(stats, cap)
    let score = 0
    if (kind === 'dip') {
      score = stats.slowShare * 3 + (1 - stats.lowFps / cap) * 40
    } else if (kind === 'shaky') {
      score = stats.jitter * 2 + stats.stuttersPerMinute
    } else {
      score = (stats.motion / Math.max(0.5, motionFloor)) * 25 + (stats.fps / cap) * 30 - stats.jitter * 2
    }
    windows.push({
      id: crypto.randomUUID(),
      kind,
      start: Math.round(from * 100) / 100,
      end: Math.round((from + span) * 100) / 100,
      score: Math.round(score * 10) / 10,
      fps: stats.fps,
      lowFps: stats.lowFps,
      jitter: stats.jitter,
      stutters: stats.stuttersPerMinute,
      slowShare: stats.slowShare,
      motion: stats.motion,
      note: noteFor(kind, stats, cap),
    })
  }

  // A dip reads best with a little healthy gameplay in front of it, so the
  // window opens early and lets the drop land inside the clip.
  for (const [from, to] of runsOf(lowFlags, 2)) {
    const length = clamp(to - from + 16, MIN_WINDOW, MAX_WINDOW)
    addWindow(from - Math.min(11, Math.max(0, length - (to - from) - 4)), length)
  }
  for (const [from, to] of runsOf(shakyFlags, 3)) {
    addWindow((from + to) / 2 - MAX_WINDOW / 2, clamp(to - from + 14, MIN_WINDOW, MAX_WINDOW))
  }
  for (const [from, to] of runsOf(solidFlags, 16)) {
    // Prefer the busiest stretch of a long steady run.
    const span = clamp(to - from, MIN_WINDOW, MAX_WINDOW)
    let bestFrom = from
    let bestMotion = -1
    const last = Math.max(from, to - span)
    for (let cursor = from; cursor <= last; cursor += Math.max(1, Math.floor((to - from) / 24))) {
      const stats = windowStats({ gapTimes, gapMs, seconds, start: cursor, end: cursor + span, cap })
      if (stats && stats.motion > bestMotion) {
        bestMotion = stats.motion
        bestFrom = cursor
      }
    }
    addWindow(bestFrom, span)
  }

  // Keep the strongest of each kind, drop anything that mostly overlaps a better
  // window of the same badge, and cap the list to something a person can read.
  const order = { solid: 0, shaky: 1, dip: 2 }
  windows.sort((a, b) => order[a.kind] - order[b.kind] || b.score - a.score)
  const kept = []
  const perKind = { solid: 0, shaky: 0, dip: 0 }
  for (const candidate of windows) {
    if (perKind[candidate.kind] >= 4) continue
    const overlaps = kept.some((entry) => {
      if (entry.kind !== candidate.kind) return false
      const shared = Math.min(entry.end, candidate.end) - Math.max(entry.start, candidate.start)
      return shared > (candidate.end - candidate.start) * 0.5
    })
    if (overlaps) continue
    kept.push(candidate)
    perKind[candidate.kind] += 1
  }

  const result = {
    kind: 'highlights',
    duration: Math.round(info.duration * 100) / 100,
    fps,
    cap,
    overlay,
    windows: kept,
    series: perSecondFps.map((value, index) => (valid[index] ? value : -1)),
    scannedSeconds: seconds.length,
    frozenSeconds: valid.filter((value) => !value).length,
  }

  try {
    fs.writeFileSync(disk, JSON.stringify(result))
  } catch {
    /* the scan is still usable without its cache */
  }

  ctx.progress(100, { stage: 'Scanned' })
  ctx.log(
    `${kept.length} windows · cap ${cap} fps · ${result.frozenSeconds}s of still picture left out`,
  )
  return { outputs: [], result }
}

// ---------------------------------------------------------------------------
// vertical export
// ---------------------------------------------------------------------------

const SHORT_W = 1080
const SHORT_H = 1920

/**
 * Build the filter graph that turns one window of a 16:9 capture into a 9:16
 * clip with the overlay lifted out and pinned where it stays readable.
 *
 * `fit` keeps the whole frame at full width, so the HUD, the corners and the
 * overlay's outer columns all survive; blurred fill covers the rest. `crop`
 * fills the canvas with picture and loses both sides.
 */
export function shortFilter({ info, overlay, layout, sourceStart, sourceEnd }) {
  const W = info.video.width
  const H = info.video.height
  const gameH = H - overlay.h
  const stripH = Math.max(2, Math.round((SHORT_W * overlay.h) / overlay.w / 2) * 2)
  const stripY = 168
  const pad = 22

  let graph
  let bandY = 0
  if (layout === 'crop') {
    const cropW = Math.round((gameH * 9) / 16 / 2) * 2
    const cropX = Math.round((W - cropW) / 2)
    graph = [
      `[0:v]split=2[cg][cs]`,
      `[cg]crop=${W}:${gameH}:0:${overlay.h},crop=${cropW}:${gameH}:${cropX}:0,scale=${SHORT_W}:${SHORT_H}:flags=lanczos,setsar=1[game]`,
      `[cs]crop=${overlay.w}:${overlay.h}:${overlay.x}:${overlay.y},scale=${SHORT_W}:${stripH}:flags=lanczos,setsar=1[strip]`,
      `[game]drawbox=x=0:y=${stripY - pad}:w=${SHORT_W}:h=${stripH + pad * 2}:color=black@0.45:t=fill[boxed]`,
      `[boxed][strip]overlay=0:${stripY}[out]`,
    ].join(';')
  } else {
    const bandH = Math.max(2, Math.round((SHORT_W * gameH) / W / 2) * 2)
    bandY = Math.round((SHORT_H - bandH) / 2)
    graph = [
      `[0:v]split=3[g][b][s]`,
      `[g]crop=${W}:${gameH}:0:${overlay.h},scale=${SHORT_W}:${bandH}:flags=lanczos,setsar=1[game]`,
      `[b]scale=${SHORT_W}:${SHORT_H}:force_original_aspect_ratio=increase,crop=${SHORT_W}:${SHORT_H},gblur=sigma=40[bg]`,
      `[s]crop=${overlay.w}:${overlay.h}:${overlay.x}:${overlay.y},scale=${SHORT_W}:${stripH}:flags=lanczos,setsar=1[strip]`,
      `[bg][game]overlay=0:${bandY}[base]`,
      `[base]drawbox=x=0:y=${stripY - pad}:w=${SHORT_W}:h=${stripH + pad * 2}:color=black@0.45:t=fill[boxed]`,
      `[boxed][strip]overlay=0:${stripY}[out]`,
    ].join(';')
  }

  return { graph, stripH, bandY, sourceStart, sourceEnd }
}

export async function exportShort(ctx, params) {
  const source = params?.source
  if (!source || !fs.existsSync(source)) throw new Error('Source file is missing')
  const info = await probe(source)
  if (!info.video) throw new Error('This source has no video to cut')

  const start = Math.max(0, Number(params.start) || 0)
  const end = Math.min(info.duration, Number(params.end) || 0)
  const span = end - start
  if (!(span > 0.5)) throw new Error('That window is empty')

  const overlay = params.overlay && params.overlay.w > 8 ? params.overlay : overlayRegion(info)
  const layout = params.layout === 'crop' ? 'crop' : 'fit'
  const quality = clamp(Math.round(Number(params.quality) || 19), 12, 30)

  const outDir = params.outDir?.trim() ? params.outDir : settings.outDir
  ensureDir(outDir)
  const base = String(params.name || path.basename(source, path.extname(source)))
  const label = String(params.label || params.kind || 'Highlight')
  const suffix = params.index ? ` ${params.index}` : ''
  const target = uniquePath(path.join(outDir, `${safeName(`${base} - ${label}${suffix}`, 'short')}.mp4`))

  const { graph } = shortFilter({ info, overlay, layout, sourceStart: start, sourceEnd: end })

  const args = [
    '-v', 'error', '-nostdin',
    '-ss', start.toFixed(3),
    '-t', span.toFixed(3),
    '-i', source,
    '-filter_complex', graph,
    '-map', '[out]',
    '-map', '0:a:0?',
    '-c:v', 'libx264',
    '-preset', 'veryfast',
    '-crf', String(quality),
    '-pix_fmt', 'yuv420p',
    '-profile:v', 'high',
    '-c:a', 'aac',
    '-b:a', '192k',
    '-movflags', '+faststart',
    '-y', target,
  ]

  ctx.stage?.(`Rendering ${Math.round(span)}s`)
  ctx.log(`${path.basename(source)} ${start.toFixed(1)}s → ${end.toFixed(1)}s · ${layout} · ${SHORT_W}x${SHORT_H}`)

  const { done } = runFfmpeg({
    ffmpeg: tools().ffmpeg,
    args,
    totalSec: span,
    onProgress: (progress) => ctx.progress(progress.percent, progress),
    onLog: (line) => ctx.log(line),
    onChild: (child) => ctx.onChild(child),
  })
  const res = await done
  if (ctx.isCanceled()) {
    try {
      fs.rmSync(target, { force: true })
    } catch {
      /* nothing written */
    }
    throw new Error('Canceled')
  }
  if (res.code !== 0) {
    try {
      fs.rmSync(target, { force: true })
    } catch {
      /* nothing written */
    }
    const tail = (res.tail ?? []).filter((line) => /error|invalid|failed|could not|no such/i.test(line))
    throw new Error(tail.slice(-4).join('\n') || 'FFmpeg could not render that clip')
  }

  const stat = fs.statSync(target)
  const outInfo = await probe(target).catch(() => null)
  return {
    outputs: [{ path: target, size: stat.size, duration: outInfo?.duration ?? span }],
    result: { window: { start, end }, layout, width: SHORT_W, height: SHORT_H },
  }
}

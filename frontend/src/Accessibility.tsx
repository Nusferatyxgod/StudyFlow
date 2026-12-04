import { useEffect, useId, useRef, useState } from 'react'
import './Accessibility.css'

const key = 'studyflow.accessibility.v1'
type Theme = 'system' | 'light' | 'dark'
type Preferences = { scale: 100 | 115 | 130; contrast: boolean; theme: Theme; motion: boolean }
const themes: [Theme, string][] = [['light', 'Светлая'], ['dark', 'Тёмная'], ['system', 'Как в системе']]
const defaults: Preferences = { scale: 100, contrast: false, theme: 'system', motion: false }
function readPreferences(): Preferences {
  try {
    const value = JSON.parse(localStorage.getItem(key) ?? '{}') as Partial<Preferences> | null
    return {
      scale: value?.scale === 115 || value?.scale === 130 ? value.scale : 100,
      contrast: value?.contrast === true, theme: value?.theme === 'light' || value?.theme === 'dark' ? value.theme : 'system',
      motion: value?.motion === true,
    }
  } catch { return defaults }
}

export default function Accessibility() {
  const [prefs, setPrefs] = useState(readPreferences)
  const [open, setOpen] = useState(false)
  const trigger = useRef<HTMLButtonElement>(null)
  const closeButton = useRef<HTMLButtonElement>(null)
  const dialog = useRef<HTMLDialogElement>(null)
  const heading = useId()
  const id = useId()

  useEffect(() => {
    const root = document.documentElement
    root.dataset.sfScale = String(prefs.scale)
    root.toggleAttribute('data-sf-contrast', prefs.contrast)
    const system = window.matchMedia('(prefers-color-scheme: dark)')
    const updateTheme = () => {
      root.dataset.sfTheme = prefs.theme === 'system' ? (system.matches ? 'dark' : 'light') : prefs.theme
    }
    updateTheme()
    system.addEventListener('change', updateTheme)
    root.toggleAttribute('data-sf-motion', prefs.motion)
    try { localStorage.setItem(key, JSON.stringify(prefs)) } catch { /* Defaults still work when storage is disabled. */ }
    return () => {
      delete root.dataset.sfScale
      root.removeAttribute('data-sf-contrast')
      delete root.dataset.sfTheme
      system.removeEventListener('change', updateTheme)
      root.removeAttribute('data-sf-motion')
    }
  }, [prefs])
  useEffect(() => {
    if (!open) return
    const element = dialog.current
    if (!element) return
    element.showModal()
    closeButton.current?.focus()
    return () => element.close()
  }, [open])
  function dismiss() {
    setOpen(false)
    requestAnimationFrame(() => trigger.current?.focus())
  }
  return <div className="sf-accessibility">
    <button type="button" ref={trigger} className="sf-accessibility__trigger" aria-label="Доступность" aria-haspopup="dialog"
      aria-expanded={open} aria-controls={open ? id : undefined} onClick={() => setOpen(true)}>
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
        <circle cx="12" cy="12" r="10"/><circle cx="12" cy="7.5" r="1" fill="currentColor" stroke="none"/>
        <path d="M7.5 10 12 11l4.5-1M12 11v3m0 0-2.5 3.6M12 14l2.5 3.6"/>
      </svg><span>Доступность</span>
    </button>
    {open && <dialog id={id} ref={dialog} className="sf-accessibility__dialog" aria-labelledby={heading}
      onCancel={event => { event.preventDefault(); dismiss() }}
      onClick={event => { if (event.currentTarget === event.target) dismiss() }}>
      <div className="sf-accessibility__content">
        <header className="sf-accessibility__heading"><h2 id={heading}>Доступность</h2>
          <button type="button" ref={closeButton} aria-label="Закрыть настройки доступности" onClick={dismiss}>×</button></header>
        <p>Настройки действуют на всех страницах и сохраняются в этом браузере.</p>
        <fieldset><legend>Тема оформления</legend>
          <div className="sf-accessibility__scales">{themes.map(([theme, title]) =>
            <button type="button" key={theme} aria-pressed={theme === prefs.theme}
              onClick={() => setPrefs({ ...prefs, theme })}>{title}</button>)}</div>
        </fieldset>
        <fieldset><legend>Масштаб интерфейса</legend>
          <div className="sf-accessibility__scales">{([100, 115, 130] as const).map(scale =>
            <button type="button" key={scale} aria-pressed={scale === prefs.scale}
              onClick={() => setPrefs({ ...prefs, scale })}>{scale}%</button>)}</div>
        </fieldset>
        <label><input type="checkbox" checked={prefs.contrast} onChange={event => setPrefs({ ...prefs, contrast: event.target.checked })}/>
          <span><strong>Высокий контраст</strong><small>Более чёткие текст и границы.</small></span></label>
        <label><input type="checkbox" checked={prefs.motion} onChange={event => setPrefs({ ...prefs, motion: event.target.checked })}/>
          <span><strong>Меньше анимации</strong><small>Без плавной прокрутки и эффектов движения.</small></span></label>
        <button type="button" className="sf-accessibility__reset" onClick={() => setPrefs(defaults)}>Сбросить настройки</button>
      </div>
    </dialog>}
  </div>
}

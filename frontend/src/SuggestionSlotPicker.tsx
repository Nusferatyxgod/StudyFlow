import { useId, useRef, useState } from 'react'
import './SuggestionSlotPicker.css'

// Standard pair times observed in the bundled DSTU schedule snapshot.
export const standardPairs = [
  '08:30-10:05', '10:15-11:50', '12:00-13:35', '14:15-15:50',
  '16:00-17:35', '17:45-19:20', '19:30-21:05',
]

export default function SuggestionSlotPicker({ intervals, onApply, disabled }: {
  intervals: string
  onApply: (value: string) => void
  disabled?: boolean
}) {
  const [selected, setSelected] = useState<string[]>([])
  const [open, setOpen] = useState(false)
  const dialog = useRef<HTMLDialogElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const title = useId()
  function show() {
    const current = new Set(intervals.split(',').map(part => part.trim().replace(/\s*[-–]\s*/, '-')))
    setSelected(standardPairs.filter(pair => current.has(pair)))
    dialog.current?.showModal()
    setOpen(true)
  }
  function close() {
    dialog.current?.close()
  }
  return <>
    <button type="button" ref={trigger} aria-haspopup="dialog" aria-expanded={open} aria-controls={title + '-dialog'}
      disabled={disabled} onClick={show}>Выбрать пары</button>
    <dialog id={title + '-dialog'} className="sf-slot-picker" ref={dialog} aria-labelledby={title}
      onClick={event => { if (event.target === event.currentTarget) close() }}
      onClose={() => { setOpen(false); trigger.current?.focus({ preventScroll: true }) }}>
      <div className="sf-slot-picker__body">
        <div className="sf-slot-picker__head">
          <h3 id={title}>Выбрать пары для поиска</h3>
          <button type="button" onClick={close} aria-label="Закрыть выбор пар">×</button>
        </div>
        <p>Обычные пары ДГТУ, время московское. Это интервалы для проверки, а не список уже свободных пар.</p>
        <fieldset className="sf-slot-picker__list">
          <legend className="sr-only">Допустимые пары</legend>
          {standardPairs.map((pair, index) => <label className="check" key={pair}>
            <input type="checkbox" checked={selected.includes(pair)} onChange={event => {
              const checked = event.target.checked
              setSelected(items => checked ? [...items, pair] : items.filter(item => item !== pair))
            }} />
            <span>{index + 1}-я пара</span><strong>{pair.replace('-', '–')}</strong>
          </label>)}
        </fieldset>
        <p className="sf-slot-picker__hint">Выбор заменит список интервалов. Необычное время можно вписать вручную после этого.</p>
        <div className="sf-slot-picker__actions">
          <button type="button" onClick={() => setSelected(selected.length === standardPairs.length ? [] : [...standardPairs])}>
            {selected.length === standardPairs.length ? 'Снять все' : 'Выбрать все'}
          </button>
          <button type="button" disabled={!selected.length} onClick={() => {
            onApply(standardPairs.filter(pair => selected.includes(pair)).join(', '))
            close()
          }}>Применить{selected.length ? ` (${selected.length})` : ''}</button>
        </div>
      </div>
    </dialog>
  </>
}

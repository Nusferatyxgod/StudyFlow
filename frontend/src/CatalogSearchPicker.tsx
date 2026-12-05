import { useEffect, useMemo, useRef, useState } from 'react'
import type { KeyboardEvent } from 'react'
import './CatalogSearchPicker.css'

type Option = { id: number; name: string; code?: string | null }

const limit = 12
function normalize(value: string) {
  return value.toLocaleLowerCase('ru').replace(/ё/g, 'е').replace(/[^\p{L}\p{N}]+/gu, ' ').trim()
}

export default function CatalogSearchPicker({ id, label, options, value, selectedName, disabled, placeholder, onChange, required = true, clearable = true }: {
  id: string; label: string; options: Option[]; value: number; selectedName?: string; disabled?: boolean;
  placeholder: string; onChange: (value: number) => void; required?: boolean; clearable?: boolean
}) {
  const [query, setQuery] = useState<string | null>(null)
  const [open, setOpen] = useState(false)
  const [active, setActive] = useState(-1)
  const inputRef = useRef<HTMLInputElement>(null)
  const listRef = useRef<HTMLUListElement>(null)
  const listId = id + '-options'
  const hintId = id + '-hint'
  const index = useMemo(() => {
    const nameCounts = new Map<string, number>()
    for (const option of options) nameCounts.set(option.name, (nameCounts.get(option.name) ?? 0) + 1)
    return options.map(option => {
      const name = normalize(option.name)
      const haystack = normalize([option.name, option.code].filter(Boolean).join(' '))
      return { option, name, haystack, compact: haystack.replaceAll(' ', ''), duplicate: (nameCounts.get(option.name) ?? 0) > 1 }
    })
  }, [options])
  const text = query ?? (value ? selectedName ?? options.find(option => option.id === value)?.name ?? '' : '')
  const needle = normalize(text)
  const results = useMemo(() => {
    if (!open || !needle) return { count: 0, visible: [] as typeof index }
    const words = needle.split(' ')
    const compact = needle.replaceAll(' ', '')
    const buckets: (typeof index)[] = [[], [], []]
    let count = 0
    for (const row of index) {
      if (!(words.every(word => row.haystack.includes(word)) || row.compact.includes(compact))) continue
      count++
      const bucket = buckets[row.name === needle ? 0 : row.name.startsWith(needle) ? 1 : 2]
      if (bucket.length < limit) bucket.push(row)
    }
    return { count, visible: buckets.flat().slice(0, limit) }
  }, [open, needle, index])
  const expanded = !disabled && open && results.visible.length > 0
  useEffect(() => {
    const el = listRef.current?.children[active]
    if (expanded && el instanceof HTMLElement) {
      const rect = el.getBoundingClientRect()
      const list = listRef.current
      if (!list) return
      const viewport = list.getBoundingClientRect()
      if (rect.top < viewport.top) list.scrollTop -= viewport.top - rect.top
      else if (rect.bottom > viewport.bottom) list.scrollTop += rect.bottom - viewport.bottom
    }
  }, [active, expanded])

  function close() { setOpen(false); setActive(-1); setQuery(null) }
  function choose(option: Option) { onChange(option.id); close(); inputRef.current?.focus() }
  function keyDown(event: KeyboardEvent<HTMLInputElement>) {
    if (event.key === 'Escape' && open) { event.preventDefault(); event.stopPropagation(); close(); return }
    if (event.key === 'Enter' && open) {
      event.preventDefault()
      const match = results.visible[active]
      if (match) choose(match.option)
      return
    }
    if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return
    event.preventDefault()
    if (!open) {
      setOpen(true)
      setActive(0)
      return
    }
    if (results.visible.length) {
      const length = results.visible.length
      setActive(current => current < 0 ? (event.key === 'ArrowDown' ? 0 : length - 1) : (current + (event.key === 'ArrowDown' ? 1 : -1) + length) % length)
    }
  }
  return <div className="catalog-search-picker">
    <label htmlFor={id}>{label}</label>
    <div className="catalog-search-picker__control">
      <input id={id} ref={inputRef} role="combobox" aria-autocomplete="list" aria-expanded={expanded}
        aria-controls={listId} aria-activedescendant={expanded && active >= 0 && active < results.visible.length ? listId + '-' + results.visible[active].option.id : undefined}
        aria-describedby={hintId} autoComplete="off" spellCheck={false} required={required} disabled={disabled}
        placeholder={placeholder} value={text}
        onFocus={event => event.currentTarget.select()}
        onChange={event => { setQuery(event.target.value); setOpen(true); setActive(-1) }}
        onBlur={close} onKeyDown={keyDown} />
      {clearable && !!value && !disabled && <button type="button" className="catalog-search-picker__clear"
        aria-label={`Очистить: ${label}`} onMouseDown={event => event.preventDefault()}
        onClick={() => { onChange(0); close(); inputRef.current?.focus() }}>×</button>}
    </div>
    <p id={hintId} className="catalog-search-picker__hint" role="status">{!disabled && open && needle
      ? results.count === 0 ? 'Ничего не найдено.' : results.count > limit ? `Первые ${limit} из ${results.count}. Уточни запрос.` : `Найдено: ${results.count}.`
      : ''}</p>
    <ul className="catalog-search-picker__options" id={listId} role="listbox" aria-label={label + ': результаты'} ref={listRef} hidden={!expanded}>
      {expanded && results.visible.map(({ option, duplicate }, position) => <li id={listId + '-' + option.id} key={option.id} role="option"
        aria-selected={position === active} onMouseDown={event => event.preventDefault()} onClick={() => choose(option)}>
        <span>{option.name}</span>{(option.code || duplicate) && <small>{option.code}{duplicate && ` · №${option.id}`}</small>}
      </li>)}
    </ul>
  </div>
}
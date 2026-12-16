import { useRef, useState } from 'react'
import { api } from './api'
import './CalendarSubscription.css'

export default function CalendarSubscription({ group }: { group: string }) {
  const input = useRef<HTMLInputElement>(null)
  const [notice, setNotice] = useState('')
  const [status, setStatus] = useState<'idle' | 'loading' | 'ready' | 'empty' | 'error'>('idle')
  const url = new URL('/api/public/schedule.ics', window.location.origin)
  url.searchParams.set('group', group)
  const local = ['localhost', '[::1]'].includes(url.hostname) || url.hostname.startsWith('127.')

  async function check() {
    setStatus('loading')
    try {
      const current = await api<{ revision: number }>('/api/public/version', { cache: 'no-store' })
      setStatus(current.revision > 0 ? 'ready' : 'empty')
    } catch { setStatus('error') }
  }

  async function copy() {
    try {
      await navigator.clipboard.writeText(url.href)
      setNotice('Ссылка скопирована.')
    } catch {
      input.current?.focus()
      input.current?.select()
      setNotice('Скопируйте выделенную ссылку вручную.')
    }
  }

  return <details className="calendar-subscription" onToggle={event => {
    setNotice('')
    if (event.currentTarget.open && status !== 'loading') void check()
  }}>
    <summary>Подписаться на расписание</summary>
    {status === 'loading' && <p role="status">Проверяем публикацию…</p>}
    {status === 'empty' && <p role="status">Для подписки нужно опубликовать расписание с датами.</p>}
    {status === 'error' && <p role="alert">Не удалось проверить расписание. <button type="button" onClick={check}>Повторить</button></p>}
    {status === 'ready' && <>
      <p>В календаре выберите «Подписка по URL» и вставьте ссылку. Все пары группы <strong>{group}</strong> за прошлые 30 и ближайшие 365 дней обновятся при синхронизации календаря со StudyFlow.</p>
      {local && <p className="calendar-subscription__local"><strong>Только на этом компьютере.</strong> Для подписки с телефона нужен доступный ему адрес сервера StudyFlow.</p>}
      <div className="calendar-subscription__url">
        <input ref={input} aria-label="Ссылка на календарь группы" value={url.href} readOnly onFocus={event => event.target.select()} />
        <button type="button" onClick={copy}>Скопировать ссылку</button>
      </div>
      <p role="status">{notice}</p>
      <a href={url.href} download="studyflow.ics">Скачать .ics без обновлений</a>
    </>}
  </details>
}

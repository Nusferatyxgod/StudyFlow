import { useCallback, useEffect, useId, useState } from 'react'
import type { FormEvent } from 'react'
import { api, ApiError, errorMessage } from './api'
import type { Data } from './CatalogPanel'
import UnavailabilityFields from './UnavailabilityFields'
import { emptyUnavailability } from './unavailability'
import type { UnavailabilityItem, UnavailabilityReference } from './unavailability'

export default function UnavailabilityEditor({ reference, token, data, onSaved, onClose }: {
  reference: UnavailabilityReference; token: string; data: Data; onSaved: () => void; onClose: () => void
}) {
  const [item, setItem] = useState<UnavailabilityItem | null>(null)
  const [input, setInput] = useState(emptyUnavailability)
  const [loading, setLoading] = useState(true)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const [conflict, setConflict] = useState(false)
  const [acknowledged, setAcknowledged] = useState(false)
  const [revision, setRevision] = useState(0)
  const title = useId()
  const focusEditor = useCallback((node: HTMLElement | null) => node?.focus(), [])
  const path = `/api/planning/unavailability/${reference.id}`

  useEffect(() => {
    const controller = new AbortController()
    api<UnavailabilityItem>(path, { signal: controller.signal }, token).then(value => {
      if (controller.signal.aborted) return
      setItem(value)
      setInput({ ...value.input, startsAt: value.input.startsAt.slice(0, 5), endsAt: value.input.endsAt.slice(0, 5) })
      setLoading(false)
    }).catch(reason => {
      if (!controller.signal.aborted) { setError(errorMessage(reason)); setLoading(false) }
    })
    return () => controller.abort()
  }, [path, token, revision])

  function reload() {
    setLoading(true); setError(''); setConflict(false); setAcknowledged(false); setItem(null)
    setRevision(value => value + 1)
  }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!item || saving || conflict || (item.version !== reference.version && !acknowledged)) return
    setSaving(true); setError('')
    try {
      await api(path, { method: 'PUT', body: JSON.stringify({ version: item.version, input }) }, token)
      onSaved()
    } catch (reason) {
      setConflict(reason instanceof ApiError && reason.status === 409)
      setError(errorMessage(reason))
    } finally { setSaving(false) }
  }

  return <section className="card restriction-editor" aria-labelledby={title} tabIndex={-1} ref={focusEditor}>
    <h5 id={title}>Изменить ограничение №{reference.id}</h5>
    {loading && <p role="status">Загружаем актуальное ограничение…</p>}
    {error && <p role="alert">{error}</p>}
    {item && !conflict && item.version !== reference.version &&
      <p role="note">После расчёта ограничение изменилось. Загружена версия {item.version}, в отчёте указана версия {reference.version}.
        {!acknowledged && <button type="button" onClick={() => setAcknowledged(true)}>Редактировать актуальную версию</button>}
      </p>}
    {item && <UnavailabilityFields key={revision} input={input} setInput={setInput} data={data}
      disabled={saving || conflict || (item.version !== reference.version && !acknowledged)} onSubmit={save} />}
    <div className="actions">
      {!loading && (conflict || !item) && <button type="button" onClick={reload}>Загрузить актуальную версию</button>}
      <button type="button" disabled={saving} onClick={onClose}>Закрыть редактор ограничения</button>
    </div>
  </section>
}

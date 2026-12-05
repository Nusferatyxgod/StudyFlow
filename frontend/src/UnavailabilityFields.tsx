import CatalogSearchPicker from './CatalogSearchPicker'
import { useId, useState } from 'react'
import type { FormEvent } from 'react'
import type { Data } from './CatalogPanel'

import { unavailableWeekdays } from './unavailability'
import type { UnavailabilityInput } from './unavailability'

export default function UnavailabilityFields({ input, setInput, data, disabled, onSubmit }: {
  input: UnavailabilityInput; setInput: (input: UnavailabilityInput) => void; data: Data; disabled: boolean;
  onSubmit: (event: FormEvent<HTMLFormElement>) => void
}) {
  const controlId = useId()
  const [excluded, setExcluded] = useState('')
  return <form onSubmit={event => { if (!input.resourceId) { event.preventDefault(); return }; onSubmit(event) }}><fieldset disabled={disabled}>
      <label htmlFor={`${controlId}-kind`}>Тип ресурса</label><select id={`${controlId}-kind`} value={input.kind} onChange={e => setInput({ ...input, kind: e.target.value as UnavailabilityInput['kind'], resourceId: 0, subgroup: 0 })}><option value="teachers">Преподаватель</option><option value="rooms">Аудитория</option><option value="groups">Группа</option></select>
      <CatalogSearchPicker key={input.kind} id={`${controlId}-resource`} label="Ресурс" value={input.resourceId}
        options={data[input.kind]} placeholder={input.kind === 'teachers' ? 'Введи фамилию преподавателя' : input.kind === 'rooms' ? 'Введи номер аудитории' : 'Введи название группы'}
        onChange={resourceId => setInput({ ...input, resourceId })} />
      {input.kind === 'groups' && <><label htmlFor={`${controlId}-subgroup`}>Подгруппа (0 — вся группа)</label><input id={`${controlId}-subgroup`} type="number" min={0} max={100} required value={input.subgroup} onChange={e => setInput({ ...input, subgroup: Number(e.target.value) })} /></>}
      <label htmlFor={`${controlId}-date`}>Дата недоступности</label><input id={`${controlId}-date`} type="date" min="2000-01-01" max="2100-12-31" required value={input.date} onChange={e => setInput({ ...input, date: e.target.value })} />
      <label className="check"><input type="checkbox" checked={input.until !== null} onChange={e => { setExcluded(''); setInput({ ...input, until: e.target.checked ? '' : null, weekdays: e.target.checked ? [] : null, excludedDates: e.target.checked ? [] : null }) }} />Повторять еженедельно</label>
      {input.until !== null && <><label htmlFor={`${controlId}-until`}>Последняя дата повторения</label><input id={`${controlId}-until`} type="date" min={input.date || '2000-01-01'} max="2100-12-31" required value={input.until} onChange={e => setInput({ ...input, until: e.target.value })} />
        <fieldset><legend>Дни повторения недоступности</legend>{unavailableWeekdays.map((day, index) => <label className="check" key={day}><input type="checkbox" checked={(input.weekdays ?? []).includes(index + 1)} onChange={e => setInput({ ...input, weekdays: e.target.checked ? [...(input.weekdays ?? []), index + 1] : (input.weekdays ?? []).filter(value => value !== index + 1) })} />{day}</label>)}</fieldset>
        <fieldset><legend>Исключения из недоступности</legend><label htmlFor={`${controlId}-excluded`}>Дата исключения</label><input id={`${controlId}-excluded`} type="date" min={input.date} max={input.until || undefined} value={excluded} onChange={e => setExcluded(e.target.value)} /><button type="button" disabled={!excluded || (input.excludedDates ?? []).includes(excluded)} onClick={() => { setInput({ ...input, excludedDates: [...(input.excludedDates ?? []), excluded] }); setExcluded('') }}>Добавить исключение</button>
          <ul>{(input.excludedDates ?? []).map(date => <li key={date}>{date} <button type="button" onClick={() => setInput({ ...input, excludedDates: (input.excludedDates ?? []).filter(value => value !== date) })}>Убрать исключение {date}</button></li>)}</ul>
        </fieldset></>}
      <label htmlFor={`${controlId}-start`}>Начало недоступности</label><input id={`${controlId}-start`} type="time" required value={input.startsAt} onChange={e => setInput({ ...input, startsAt: e.target.value })} />
      <label htmlFor={`${controlId}-end`}>Конец недоступности</label><input id={`${controlId}-end`} type="time" required value={input.endsAt} onChange={e => setInput({ ...input, endsAt: e.target.value })} />
      <label htmlFor={`${controlId}-reason`}>Причина недоступности</label><input id={`${controlId}-reason`} required maxLength={300} value={input.reason} onChange={e => setInput({ ...input, reason: e.target.value })} />
      <button type="submit" disabled={!input.resourceId || (input.until !== null && !input.weekdays?.length)}>Сохранить ограничение</button>
    </fieldset></form>
}

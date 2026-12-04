export type UnavailabilityInput = { kind: 'teachers' | 'rooms' | 'groups'; resourceId: number; subgroup: number; date: string; startsAt: string; endsAt: string; reason: string; until: string | null; weekdays: number[] | null; excludedDates: string[] | null }
export type UnavailabilityReference = { id: number; version: number }
export type UnavailabilityItem = UnavailabilityReference & { input: UnavailabilityInput }
export const emptyUnavailability = (): UnavailabilityInput => ({ kind: 'teachers', resourceId: 0, subgroup: 0, date: '', startsAt: '', endsAt: '', reason: '', until: null, weekdays: null, excludedDates: null })
export const unavailableWeekdays = ['Понедельник', 'Вторник', 'Среда', 'Четверг', 'Пятница', 'Суббота', 'Воскресенье']

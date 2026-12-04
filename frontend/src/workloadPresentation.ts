import type { Data } from './CatalogPanel'

export type CatalogName = (kind: keyof Data, id: number) => string
export type WorkloadIdentity = {
  subjectId: number
  kind: string
  participants: { groupId: number; subgroup: number }[]
}
export type UnplacedWorkload = {
  workloadId: number
  count: number
  reason: string
  weeks?: { weekStart: string; count: number; reason: string }[] | null
}

export function workloadLabel(workloadId: number, identity: WorkloadIdentity | undefined, name: CatalogName) {
  if (!identity) return `Нагрузка №${workloadId}`
  const groups = identity.participants.map(p => name('groups', p.groupId) + (p.subgroup ? ` (подгруппа ${p.subgroup})` : '')).join(', ')
  return [name('subjects', identity.subjectId), identity.kind, groups].filter(Boolean).join(' · ')
}

// Guidance is deliberately phrased as a check, not as a diagnosis inferred from an example conflict.
export function nextStep(reason: string) {
  const message = reason.toLocaleLowerCase('ru-RU')
  if (message.startsWith('запись справочника удалена')) return 'Откройте «Учебная нагрузка» и заново выберите удалённую дисциплину, группу или оборудование.'
  if (message.startsWith('допустимые преподаватели не указаны')) return 'В «Учебной нагрузке» выберите допустимого преподавателя, закреплённого за дисциплиной.'
  if (message.startsWith('выбранный преподаватель удалён')) return 'Проверьте закрепления в «Справочники → Дисциплины», затем уточните преподавателя в записи нагрузки.'
  if (message.startsWith('численность группы неизвестна')) return 'Укажите численность в «Справочники → Группы» и перепроверьте вместимость аудитории.'
  if (message.startsWith('нет аудитории')) return 'В «Справочники → Аудитории» проверьте вместимость, отметку о проверенном оснащении и наличие нужного оборудования.'
  if (message.startsWith('в периоде нагрузки нет интервала') || message.startsWith('в этой неделе нет подходящих интервалов')) return 'Сверьте даты и длительность пары в нагрузке с интервалами и разметкой недель в учебном календаре.'
  if (message.startsWith('одна из причин недоступности')) return 'Проверьте указанный ресурс и интервал в разделе «Недоступность ресурсов». Это один из проверенных вариантов.'
  if (message.startsWith('один из конфликтов')) return 'Проверьте указанное пересечение в черновиках или опубликованном расписании. Другие варианты могут иметь другие ограничения.'
  if (message.startsWith('достигнут максимум занятий в неделю')) return 'Сверьте недельные ограничения и уже поставленные занятия этой нагрузки.'
  if (/(?:предел|лимит|бюджет) (?:поиска|проверок)|время поиска/.test(message)) return 'Попробуйте меньший набор нагрузок или больший лимит фонового расчёта. Остановка поиска не означает, что решения нет.'
  return 'Сверьте период и ограничения этой нагрузки. Если они верны, попробуйте пересчитать меньший набор; из этой причины нельзя сделать вывод, что решения нет.'
}

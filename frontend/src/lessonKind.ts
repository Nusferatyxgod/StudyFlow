/** Расшифровка обозначений источника без изменения сохранённой подписи. */
export function lessonKindLabel(value?: string, subjectLabel?: string): string {
  if (!value || value === 'Не определён') {
    value = subjectLabel?.match(/^\s*(зчО|зч|зач)\s+/i)?.[1] ?? value
  }
  if (!value) return ''
  const labels: Record<string, string> = {
    лек: 'Лекция', lecture: 'Лекция', лаб: 'Лабораторная', laboratory: 'Лабораторная',
    пр: 'Практика', practice: 'Практика', конс: 'Консультация', consultation: 'Консультация',
    экз: 'Экзамен', exam: 'Экзамен', зач: 'Зачёт', зч: 'Зачёт', credit: 'Зачёт',
    зчо: 'Зачёт с оценкой', graded_credit: 'Зачёт с оценкой',
  }
  return labels[value.trim().replace(/\.$/, '').toLocaleLowerCase('ru')] ?? value
}

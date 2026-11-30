export class ApiError extends Error {
  status: number
  code?: string
  constructor(status: number, message: string, code?: string) { super(message); this.status = status; this.code = code }
}
export async function api<T>(url: string, options: RequestInit = {}, token?: string): Promise<T> {
  const headers = new Headers(options.headers)
  if (options.body && !(options.body instanceof FormData) && !headers.has('Content-Type')) headers.set('Content-Type', 'application/json')
  if (token) headers.set('Authorization', `Bearer ${token}`)
  const response = await fetch(url, { ...options, headers })
  if (!response.ok) {
    const body = await response.json().catch(() => ({})) as { message?: string; code?: string }
    throw new ApiError(response.status, body.message ?? ({ 401: 'Сеанс завершён. Войдите снова.', 403: 'Недостаточно прав.', 429: 'Слишком много попыток входа. Подождите минуту.' }[response.status] ?? 'Не удалось выполнить запрос. Попробуйте ещё раз.'), body.code)
  }
  return response.status === 204 ? undefined as T : response.json() as Promise<T>
}
export function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : 'Не удалось выполнить запрос.'
}

export type ProgressLesson = { workloadId: number; number: number; subjectId: number; kind: string; participants: { groupId: number; subgroup: number }[]; teacherId: number; roomId: number; date: string; startsAt: string; endsAt: string; weekLabel?: string | null; capacityUnchecked?: boolean }
export type CalculationProgress = { phase: string; current?: number | null; total?: number | null; placed?: number | null; pass?: number | null; lesson?: ProgressLesson | null }
export async function calculationStream<T>(url: string, body: unknown, token: string, signal: AbortSignal, onProgress: (progress: CalculationProgress) => void): Promise<T> {
  const response = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${token}` }, body: JSON.stringify(body), signal })
  if (!response.ok) {
    const payload = await response.json().catch(() => ({})) as { message?: string }
    throw new ApiError(response.status, payload.message ?? ({ 401: 'Сеанс завершён. Войдите снова.', 403: 'Недостаточно прав.' }[response.status] ?? 'Не удалось запустить расчёт.'))
  }
  if (!response.body) throw new Error('Браузер не получил поток расчёта. Повторите запрос.')
  const reader = response.body.getReader(), decoder = new TextDecoder()
  let buffer = '', result: T | undefined, completed = false
  try {
    while (true) {
      const chunk = await reader.read()
      buffer += decoder.decode(chunk.value, { stream: !chunk.done })
      if (buffer.length > 8 * 1024 * 1024) throw new Error('Ответ расчёта слишком велик.')
      const lines = buffer.split('\n')
      buffer = lines.pop() ?? ''
      for (const line of lines) {
        if (!line.trim()) continue
        const event = JSON.parse(line) as { type: string; progress?: CalculationProgress; data?: T | { message?: string }; status?: number }
        if (completed) throw new Error('Получены лишние данные после завершения расчёта.')
        if (event.type === 'progress' && event.progress) onProgress(event.progress)
        else if (event.type === 'result' && event.data) { result = event.data as T; completed = true }
        else if (event.type === 'error') throw new ApiError(event.status ?? 500, (event.data as { message?: string } | undefined)?.message ?? 'Не удалось выполнить расчёт.')
        else throw new Error('Получен неизвестный ответ расчёта.')
      }
      if (chunk.done) break
    }
    if (buffer.trim() || !completed || !result) throw new Error('Расчёт прервался до получения результата. Повторите запрос.')
    return result
  } finally { reader.releaseLock() }
}

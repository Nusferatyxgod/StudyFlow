export class ApiError extends Error {
  status: number
  constructor(status: number, message: string) { super(message); this.status = status }
}
export async function api<T>(url: string, options: RequestInit = {}, token?: string): Promise<T> {
  const headers = new Headers(options.headers)
  if (options.body && !(options.body instanceof FormData) && !headers.has('Content-Type')) headers.set('Content-Type', 'application/json')
  if (token) headers.set('Authorization', `Bearer ${token}`)
  const response = await fetch(url, { ...options, headers })
  if (!response.ok) {
    const body = await response.json().catch(() => ({})) as { message?: string }
    throw new ApiError(response.status, body.message ?? ({ 401: 'Сеанс завершён. Войдите снова.', 403: 'Недостаточно прав.', 429: 'Слишком много попыток входа. Подождите минуту.' }[response.status] ?? 'Не удалось выполнить запрос. Попробуйте ещё раз.'))
  }
  return response.status === 204 ? undefined as T : response.json() as Promise<T>
}
export function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : 'Не удалось выполнить запрос.'
}

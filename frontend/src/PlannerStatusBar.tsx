export type PlannerStatus = { kind: 'busy' | 'info' | 'success' | 'error'; text: string }

const captions = { busy: 'В работе', info: 'Статус', success: 'Готово', error: 'Ошибка' }

export default function PlannerStatusBar({ status, onDismiss }: {
  status: PlannerStatus | null
  onDismiss: () => void
}) {
  const kind = status?.kind ?? 'info'
  return <aside className="planner-status" aria-label="Статус составителя" data-kind={kind}>
    <span className="planner-status__badge" aria-hidden="true">{status ? captions[kind] : 'Составитель'}</span>
    <div className="planner-status__text" tabIndex={kind === 'error' ? 0 : undefined}>
      <div role="status">{kind !== 'error' && (status?.text ?? 'Нет активных действий.')}</div>
      {kind === 'error' && <div role="alert" className="planner-status__alert">{status?.text}</div>}
    </div>
    {status && kind !== 'busy' && <button type="button" aria-label="Закрыть сообщение составителя" onClick={onDismiss}>×</button>}
  </aside>
}

import { nextStep, workloadLabel } from './workloadPresentation'
import type { CatalogName, UnplacedWorkload, WorkloadIdentity } from './workloadPresentation'

export function UnplacedList({ rows, identity, name }: {
  rows: UnplacedWorkload[]
  identity: (workloadId: number) => WorkloadIdentity | undefined
  name: CatalogName
}) {
  return <ul className="workload-diagnostics">{rows.map(row => <li key={row.workloadId}>
    <strong>{workloadLabel(row.workloadId, identity(row.workloadId), name)}</strong>
    <p>Не размещено: {row.count} · нагрузка №{row.workloadId}</p>
    <p><b>Почему:</b> {row.reason}</p>
    <p><b>Что проверить:</b> {nextStep(row.reason)}</p>
    {!!row.weeks?.length && <ul>{row.weeks.map(week => <li key={week.weekStart}>
      <b>Неделя с {week.weekStart}:</b> осталось пар: {week.count}.
      {week.reason !== row.reason && <> {week.reason} <span>{nextStep(week.reason)}</span></>}
    </li>)}</ul>}
  </li>)}</ul>
}

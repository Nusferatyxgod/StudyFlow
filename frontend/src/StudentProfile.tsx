import { useId } from 'react'
import './StudentProfile.css'

type StudentProfileProps = {
  displayName: string
  login: string
  onOpenSchedule: () => void
}

export default function StudentProfile({ displayName, login, onOpenSchedule }: StudentProfileProps) {
  const titleId = useId()

  return (
    <section className="student-profile" aria-labelledby={titleId}>
      <header className="student-profile__intro">
        <div>
          <p className="student-profile__eyebrow">Личный кабинет</p>
          <h2 id={titleId}>{displayName}</h2>
          <p>Учётная запись StudyFlow</p>
        </div>
        <span className="student-profile__role">Студент</span>
      </header>
      <div className="student-profile__body">
        <div className="student-profile__schedule">
          <span className="student-profile__icon" aria-hidden="true">▦</span>
          <div>
            <h3>Расписание занятий</h3>
            <p>Найдите пары по группе, преподавателю или аудитории.</p>
            <button type="button" onClick={onOpenSchedule}>Открыть расписание</button>
          </div>
        </div>
        <dl className="student-profile__account">
          <dt>Ваш логин</dt>
          <dd>{login}</dd>
        </dl>
      </div>
    </section>
  )
}

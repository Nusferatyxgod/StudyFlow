export type PreviousLessonSlot = { date: string; startsAt: string; endsAt: string }

export default function MovedLesson({ previous }: { previous: PreviousLessonSlot }) {
  return <strong className="lesson-replacement">
    Перенос · было {previous.date.split('-').reverse().join('.')} {previous.startsAt}–{previous.endsAt}
  </strong>
}

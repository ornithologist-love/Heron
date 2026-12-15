import { useSyncExternalStore } from 'react'

type Schedule = { id: string, label: string, schedule: string }
declare global {
  interface Window { heronSessionSchedules?: Record<string, Schedule[]> }
}

function subscribe(change: () => void) {
  window.addEventListener('heron-schedules-changed', change)
  return () => window.removeEventListener('heron-schedules-changed', change)
}

export function useSessionSchedules() {
  return useSyncExternalStore(subscribe, () => window.heronSessionSchedules, () => undefined)
}

export function scheduleTitle(items?: Schedule[]) {
  return items?.map(item => item.label + ' · ' + item.schedule).join(' · ')
}
